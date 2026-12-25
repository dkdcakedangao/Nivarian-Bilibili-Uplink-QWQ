using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NivarianBilibiliUplink
{
    public sealed class BilibiliClient
    {
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        private const string Referer = "https://www.bilibili.com/";
        private static readonly int[] MixinKeyEncTab =
        {
            46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
            27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
            37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
            22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
        };

        private readonly HttpClient apiClient;
        private readonly HttpClient noRedirectClient;
        private readonly HttpClient mediaClient;
        private readonly Func<string> cookieProvider;
        private readonly Action onSessionInvalidated;
        private readonly object wbiLock = new object();
        private string cachedMixinKey;
        private DateTimeOffset cachedMixinExpiry;

        public BilibiliClient(Func<string> cookieProvider = null, Action onSessionInvalidated = null)
        {
            this.cookieProvider = cookieProvider;
            this.onSessionInvalidated = onSessionInvalidated;
            apiClient = CreateClient(allowAutoRedirect: true, timeout: TimeSpan.FromSeconds(20));
            noRedirectClient = CreateClient(allowAutoRedirect: false, timeout: TimeSpan.FromSeconds(15));
            mediaClient = CreateClient(allowAutoRedirect: true, timeout: Timeout.InfiniteTimeSpan);
        }

        public void InvalidateWbiCache()
        {
            lock (wbiLock)
            {
                cachedMixinKey = null;
                cachedMixinExpiry = DateTimeOffset.MinValue;
            }
        }

        private static HttpClient CreateClient(bool allowAutoRedirect, TimeSpan timeout)
        {
            HttpClientHandler handler = new HttpClientHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                UseCookies = false
            };

            HttpClient client = new HttpClient(handler)
            {
                Timeout = timeout
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", Referer);
            return client;
        }

        public async Task<BilibiliVideoRef> ResolveInputAsync(string rawInput, CancellationToken token)
        {
            if (!BilibiliUrlParser.TryParse(rawInput, out BilibiliVideoRef videoRef, out string parseError))
            {
                throw new InvalidOperationException(parseError);
            }

            if (!videoRef.IsShortUrl)
            {
                return videoRef;
            }

            string currentUrl = videoRef.ShortUrl;
            int fallbackPage = videoRef.HasExplicitPage ? videoRef.Page : 1;
            bool hasFallbackPage = videoRef.HasExplicitPage;

            for (int hop = 0; hop < 3; hop++)
            {
                using (HttpRequestMessage request = CreateRequest(currentUrl, includeCookie: false))
                using (HttpResponseMessage response = await noRedirectClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    int status = (int)response.StatusCode;
                    Uri location = response.Headers.Location;
                    if (status < 300 || status >= 400 || location == null)
                    {
                        throw new InvalidOperationException("Short link did not return a redirect target.");
                    }

                    string targetUrl = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(new Uri(currentUrl), location).AbsoluteUri;
                    if (!BilibiliUrlParser.TryParse(targetUrl, out BilibiliVideoRef resolved, out string resolvedError))
                    {
                        throw new InvalidOperationException(resolvedError ?? "Short link did not resolve to a Bilibili video.");
                    }

                    if (resolved.IsShortUrl)
                    {
                        if (!hasFallbackPage && resolved.HasExplicitPage)
                        {
                            fallbackPage = resolved.Page;
                            hasFallbackPage = true;
                        }

                        currentUrl = resolved.ShortUrl;
                        continue;
                    }

                    if (resolved.SourceKind == MediaSourceKind.BilibiliVideo && !resolved.HasExplicitPage && hasFallbackPage)
                    {
                        return new BilibiliVideoRef(resolved.Bvid, resolved.Aid, fallbackPage, null, hasExplicitPage: true);
                    }

                    return resolved;
                }
            }

            throw new InvalidOperationException("Short link exceeded maximum redirect hops.");
        }

        public async Task<BilibiliVideoInfo> FetchVideoInfoAsync(BilibiliVideoRef videoRef, CancellationToken token)
        {
            if (videoRef.SourceKind == MediaSourceKind.BilibiliBangumi)
            {
                return await FetchBangumiInfoAsync(videoRef, token).ConfigureAwait(false);
            }

            string query = !string.IsNullOrEmpty(videoRef.Bvid)
                ? "bvid=" + Uri.EscapeDataString(videoRef.Bvid)
                : "aid=" + videoRef.Aid.Value;

            using (JsonDocument doc = await GetJsonAsync("https://api.bilibili.com/x/web-interface/view?" + query, token).ConfigureAwait(false))
            {
                JsonElement data = ValidateApiEnvelope(doc.RootElement, "Fetch video info");
                string bvid = GetString(data, "bvid");
                long aid = GetInt64(data, "aid");
                string title = GetString(data, "title");
                string author = data.TryGetProperty("owner", out JsonElement owner) ? GetString(owner, "name") : string.Empty;

                List<BilibiliVideoPage> pages = new List<BilibiliVideoPage>();
                if (data.TryGetProperty("pages", out JsonElement pagesEl) && pagesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in pagesEl.EnumerateArray())
                    {
                        int pageNum = GetInt32(item, "page", pages.Count + 1);
                        long cid = GetInt64(item, "cid");
                        string part = GetString(item, "part");
                        int duration = GetInt32(item, "duration", 0);
                        if (cid > 0)
                        {
                            pages.Add(new BilibiliVideoPage(pageNum, cid, part, duration, epId: 0L, bvid: bvid));
                        }
                    }
                }

                if (pages.Count == 0)
                {
                    long fallbackCid = GetInt64(data, "cid");
                    if (fallbackCid > 0)
                    {
                        pages.Add(new BilibiliVideoPage(1, fallbackCid, title, GetInt32(data, "duration", 0), epId: 0L, bvid: bvid));
                    }
                }

                if (pages.Count == 0)
                {
                    throw new InvalidOperationException("No playable video pages found.");
                }

                return new BilibiliVideoInfo(bvid, aid, title, author, pages, MediaSourceKind.BilibiliVideo);
            }
        }

        private async Task<BilibiliVideoInfo> FetchBangumiInfoAsync(BilibiliVideoRef videoRef, CancellationToken token)
        {
            string query = videoRef.EpId.HasValue
                ? "ep_id=" + videoRef.EpId.Value
                : "season_id=" + videoRef.SeasonId.Value;

            using (JsonDocument doc = await GetJsonAsync("https://api.bilibili.com/pgc/view/web/season?" + query, token).ConfigureAwait(false))
            {
                JsonElement result = ValidatePgcEnvelope(doc.RootElement, "Fetch bangumi info");
                string title = GetString(result, "title");
                long seasonId = GetInt64(result, "season_id");
                string author = result.TryGetProperty("up_info", out JsonElement upInfo) ? GetString(upInfo, "uname") : string.Empty;

                List<BilibiliVideoPage> pages = new List<BilibiliVideoPage>();
                AppendBangumiEpisodes(result, "episodes", pages);

                // 若目标 ep_id 在花絮/PV section 中，也将该分组并入选集列表。
                if (videoRef.EpId.HasValue
                    && !pages.Any(p => p.EpId == videoRef.EpId.Value)
                    && result.TryGetProperty("section", out JsonElement sections)
                    && sections.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement sec in sections.EnumerateArray())
                    {
                        List<BilibiliVideoPage> secPages = new List<BilibiliVideoPage>();
                        AppendBangumiEpisodes(sec, "episodes", secPages);
                        if (secPages.Any(p => p.EpId == videoRef.EpId.Value))
                        {
                            foreach (BilibiliVideoPage ep in secPages)
                            {
                                pages.Add(new BilibiliVideoPage(pages.Count + 1, ep.Cid, ep.PartTitle, ep.DurationSeconds, ep.EpId, ep.Bvid, ep.Badge));
                            }
                            break;
                        }
                    }
                }

                if (pages.Count == 0)
                {
                    throw new InvalidOperationException("No playable bangumi episodes found.");
                }

                string firstBvid = pages[0].Bvid;
                return new BilibiliVideoInfo(firstBvid, 0L, title, author, pages, MediaSourceKind.BilibiliBangumi, seasonId: seasonId);
            }
        }

        private static void AppendBangumiEpisodes(JsonElement container, string arrayProperty, List<BilibiliVideoPage> output)
        {
            if (!container.TryGetProperty(arrayProperty, out JsonElement episodesEl) || episodesEl.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement item in episodesEl.EnumerateArray())
            {
                long epId = GetInt64(item, "id");
                long cid = GetInt64(item, "cid");
                if (epId <= 0 || cid <= 0)
                {
                    continue;
                }

                string bvid = GetString(item, "bvid");
                string epShort = GetString(item, "title");
                string epLong = GetString(item, "long_title");
                string badge = GetString(item, "badge");
                string partTitle = string.IsNullOrWhiteSpace(epLong)
                    ? epShort
                    : (string.IsNullOrWhiteSpace(epShort) ? epLong : epShort + " " + epLong);
                int durationMs = GetInt32(item, "duration", 0);
                int durationSec = durationMs > 1000 ? durationMs / 1000 : durationMs;

                output.Add(new BilibiliVideoPage(output.Count + 1, cid, partTitle, durationSec, epId: epId, bvid: bvid, badge: badge));
            }
        }

        public async Task<BilibiliStreamInfo> FetchMp4StreamAsync(BilibiliVideoInfo video, BilibiliVideoPage page, int requestedQuality, CancellationToken token, bool preferDash = true)
        {
            if (video.SourceKind == MediaSourceKind.BilibiliBangumi)
            {
                return await FetchBangumiStreamAsync(page, requestedQuality, token, preferDash).ConfigureAwait(false);
            }

            string mixinKey = await TryGetWbiMixinKeyAsync(token).ConfigureAwait(false);
            Exception lastError = null;
            int queryQn = requestedQuality > 0 ? requestedQuality : 127;

            // 1. 优先请求 DASH 全清晰度流（fnval=4048&fourk=1），解锁 1080P/1080P+/1080P60/4K/HDR/杜比/8K 并支持分段边看边缓存。
            if (preferDash)
            {
                try
                {
                    SortedDictionary<string, string> dashParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["bvid"] = video.Bvid,
                        ["cid"] = page.Cid.ToString(),
                        ["fnval"] = "4048",
                        ["fnver"] = "0",
                        ["fourk"] = "1",
                        ["qn"] = queryQn.ToString()
                    };

                    string dashEndpoint = !string.IsNullOrEmpty(mixinKey)
                        ? "https://api.bilibili.com/x/player/wbi/playurl?" + BuildSignedQuery(dashParams, mixinKey)
                        : "https://api.bilibili.com/x/player/playurl?" + BuildQuery(dashParams);

                    using (JsonDocument doc = await GetJsonAsync(dashEndpoint, token).ConfigureAwait(false))
                    {
                        JsonElement data = ValidateApiEnvelope(doc.RootElement, "Fetch DASH playurl");
                        BilibiliStreamInfo dashStream = ParseDashStreamInfo(data, requestedQuality, MediaSourceKind.BilibiliVideo);
                        if (dashStream != null)
                        {
                            return dashStream;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    lastError = error;
                }
            }

            // 2. 回退：若该视频无 DASH（极少数老视频/特殊流），回退 durl 合一 MP4。
            string[] platforms = { null, "html5" };
            foreach (string platform in platforms)
            {
                try
                {
                    SortedDictionary<string, string> parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["bvid"] = video.Bvid,
                        ["cid"] = page.Cid.ToString(),
                        ["fnval"] = "1",
                        ["fnver"] = "0",
                        ["fourk"] = "1",
                        ["qn"] = (requestedQuality > 0 ? requestedQuality : 80).ToString()
                    };
                    if (platform != null)
                    {
                        parameters["platform"] = platform;
                        parameters["high_quality"] = "1";
                    }

                    string endpoint = !string.IsNullOrEmpty(mixinKey)
                        ? "https://api.bilibili.com/x/player/wbi/playurl?" + BuildSignedQuery(parameters, mixinKey)
                        : "https://api.bilibili.com/x/player/playurl?" + BuildQuery(parameters);

                    using (JsonDocument doc = await GetJsonAsync(endpoint, token).ConfigureAwait(false))
                    {
                        JsonElement data = ValidateApiEnvelope(doc.RootElement, "Fetch playurl");
                        BilibiliStreamInfo stream = ParseDurlStreamInfo(data, MediaSourceKind.BilibiliVideo);
                        if (stream != null)
                        {
                            return stream;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    lastError = error;
                }
            }

            throw lastError ?? new InvalidOperationException("No playable DASH or MP4 stream returned by Bilibili.");
        }

        // 番剧 PGC 播放流：优先请求 DASH 全清晰度（支持大会员 1080P+/1080P60/4K/8K 与分段边看边缓存），失败回退 durl。
        private async Task<BilibiliStreamInfo> FetchBangumiStreamAsync(BilibiliVideoPage page, int requestedQuality, CancellationToken token, bool preferDash)
        {
            int queryQn = requestedQuality > 0 ? requestedQuality : 127;
            Exception lastError = null;

            if (preferDash)
            {
                string[] dashEndpoints =
                {
                    string.Format("https://api.bilibili.com/pgc/player/web/playurl?ep_id={0}&cid={1}&qn={2}&fnval=4048&fnver=0&fourk=1", page.EpId, page.Cid, queryQn),
                    string.Format("https://api.bilibili.com/pgc/player/web/playurl?ep_id={0}&cid={1}&qn={2}&fnval=4048&fnver=0&fourk=1&try_look=1", page.EpId, page.Cid, queryQn)
                };

                foreach (string endpoint in dashEndpoints)
                {
                    try
                    {
                        using (JsonDocument doc = await GetJsonAsync(endpoint, token).ConfigureAwait(false))
                        {
                            JsonElement result = ValidatePgcEnvelope(doc.RootElement, "Fetch bangumi DASH playurl");
                            BilibiliStreamInfo dashStream = ParseDashStreamInfo(result, requestedQuality, MediaSourceKind.BilibiliBangumi);
                            if (dashStream != null)
                            {
                                return dashStream;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        lastError = error;
                    }
                }
            }

            int durlQn = requestedQuality > 0 ? requestedQuality : 80;
            string[] durlEndpoints =
            {
                string.Format("https://api.bilibili.com/pgc/player/web/playurl?ep_id={0}&cid={1}&qn={2}&fnval=1&fnver=0&fourk=1", page.EpId, page.Cid, durlQn),
                string.Format("https://api.bilibili.com/pgc/player/web/playurl?ep_id={0}&cid={1}&qn={2}&fnval=1&fnver=0&fourk=1&try_look=1&platform=html5&high_quality=1", page.EpId, page.Cid, durlQn)
            };

            foreach (string endpoint in durlEndpoints)
            {
                try
                {
                    using (JsonDocument doc = await GetJsonAsync(endpoint, token).ConfigureAwait(false))
                    {
                        JsonElement result = ValidatePgcEnvelope(doc.RootElement, "Fetch bangumi playurl");
                        BilibiliStreamInfo stream = ParseDurlStreamInfo(result, MediaSourceKind.BilibiliBangumi);
                        if (stream != null)
                        {
                            return stream;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    lastError = error;
                }
            }

            throw lastError ?? new InvalidOperationException("No playable DASH or MP4 stream returned for this bangumi episode.");
        }

        // 按字节区间拉取 DASH init / sidx / 分片媒体数据（不附带登录 Cookie，带备用 CDN 自动切换与空闲超时）。
        public async Task<byte[]> FetchByteRangeAsync(
            string primaryUrl,
            IReadOnlyList<string> backupUrls,
            long startByte,
            long endByte,
            Action<long, long> onBytesProgress,
            CancellationToken token)
        {
            if (startByte < 0 || endByte < startByte)
            {
                throw new ArgumentOutOfRangeException(nameof(startByte), "Invalid HTTP byte range.");
            }

            List<string> candidates = new List<string>();
            if (!string.IsNullOrEmpty(primaryUrl))
            {
                candidates.Add(primaryUrl);
            }

            if (backupUrls != null)
            {
                for (int i = 0; i < backupUrls.Count; i++)
                {
                    string backup = backupUrls[i];
                    if (!string.IsNullOrEmpty(backup) && !candidates.Contains(backup))
                    {
                        candidates.Add(backup);
                    }
                }
            }

            if (candidates.Count == 0)
            {
                throw new InvalidOperationException("No DASH segment URL available.");
            }

            long expectedLength = endByte - startByte + 1L;
            Exception lastError = null;

            foreach (string candidateUrl in candidates)
            {
                try
                {
                    using (HttpRequestMessage request = CreateRequest(candidateUrl, includeCookie: false))
                    {
                        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(startByte, endByte);
                        using (CancellationTokenSource headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            headerTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                            using (HttpResponseMessage response = await mediaClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false))
                            {
                                response.EnsureSuccessStatusCode();
                                const long maxUnrangedFallbackBytes = 8L * 1024 * 1024;
                                if (response.StatusCode != HttpStatusCode.PartialContent)
                                {
                                    long? fullLen = response.Content.Headers.ContentLength;
                                    if (response.StatusCode != HttpStatusCode.OK
                                        || !fullLen.HasValue
                                        || fullLen.Value > maxUnrangedFallbackBytes
                                        || startByte + expectedLength > fullLen.Value)
                                    {
                                        throw new InvalidOperationException("CDN ignored HTTP Range request (status " + (int)response.StatusCode + ").");
                                    }
                                }

                                long maxAllowedRead = response.StatusCode == HttpStatusCode.PartialContent
                                    ? expectedLength
                                    : maxUnrangedFallbackBytes;
                                int initialCapacity = expectedLength > 0 && expectedLength < 32 * 1024 * 1024 ? (int)expectedLength : 65536;
                                byte[] buffer = new byte[65536];
                                using (MemoryStream ms = new MemoryStream(initialCapacity))
                                using (Stream input = await response.Content.ReadAsStreamAsync(headerTimeout.Token).ConfigureAwait(false))
                                {
                                    long totalRead = 0L;
                                    while (true)
                                    {
                                        using (CancellationTokenSource chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                                        {
                                            chunkTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                                            int read;
                                            try
                                            {
                                                read = await input.ReadAsync(buffer, 0, buffer.Length, chunkTimeout.Token).ConfigureAwait(false);
                                            }
                                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                            {
                                                throw new TimeoutException("DASH range chunk stalled for 25 seconds.");
                                            }

                                            if (read <= 0)
                                            {
                                                break;
                                            }

                                            totalRead += read;
                                            if (totalRead > maxAllowedRead)
                                            {
                                                throw new InvalidDataException("DASH byte range response exceeded expected size.");
                                            }

                                            ms.Write(buffer, 0, read);
                                            onBytesProgress?.Invoke(totalRead, expectedLength);
                                        }
                                    }

                                    byte[] payload = ms.ToArray();
                                    if (payload.Length == 0)
                                    {
                                        throw new InvalidOperationException("DASH byte range response is empty.");
                                    }

                                    if (response.StatusCode == HttpStatusCode.OK)
                                    {
                                        if (startByte + expectedLength > payload.Length)
                                        {
                                            throw new EndOfStreamException("DASH 200 OK payload shorter than requested range.");
                                        }

                                        byte[] sliced = new byte[expectedLength];
                                        Buffer.BlockCopy(payload, (int)startByte, sliced, 0, (int)expectedLength);
                                        return sliced;
                                    }

                                    // 校验 206 返回长度，防提前断流导致残缺 moof/mdat 进入封装器（容许文件尾部截断）。
                                    long? totalEntityLen = response.Content.Headers.ContentRange?.Length;
                                    long clampedExpected = totalEntityLen.HasValue
                                        ? Math.Min(expectedLength, Math.Max(0L, totalEntityLen.Value - startByte))
                                        : expectedLength;
                                    if (payload.Length < clampedExpected)
                                    {
                                        throw new EndOfStreamException(string.Format("DASH range truncated: expected {0} bytes, got {1}.", clampedExpected, payload.Length));
                                    }

                                    return payload;
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    lastError = error;
                }
            }

            throw lastError ?? new InvalidOperationException("Failed to fetch DASH byte range.");
        }

        public async Task<string> DownloadToTempMp4Async(BilibiliStreamInfo stream, Action<float, long, long> onProgress, CancellationToken token)
        {
            List<string> candidates = new List<string>();
            if (!string.IsNullOrEmpty(stream.PrimaryUrl))
            {
                candidates.Add(stream.PrimaryUrl);
            }

            if (stream.BackupUrls != null)
            {
                foreach (string backup in stream.BackupUrls)
                {
                    if (!string.IsNullOrEmpty(backup) && !candidates.Contains(backup))
                    {
                        candidates.Add(backup);
                    }
                }
            }

            if (candidates.Count == 0)
            {
                throw new InvalidOperationException("No downloadable video URL available.");
            }

            Exception lastError = null;
            foreach (string candidateUrl in candidates)
            {
                string partPath = BilibiliTempCache.CreatePartFilePath();
                try
                {
                    await DownloadSingleUrlAsync(candidateUrl, partPath, onProgress, token).ConfigureAwait(false);
                    return BilibiliTempCache.PromoteToMp4(partPath);
                }
                catch (OperationCanceledException)
                {
                    BilibiliTempCache.DeleteFileSafe(partPath);
                    throw;
                }
                catch (Exception error)
                {
                    BilibiliTempCache.DeleteFileSafe(partPath);
                    lastError = error;
                }
            }

            throw lastError ?? new InvalidOperationException("Failed to download video stream.");
        }

        private async Task DownloadSingleUrlAsync(string url, string destinationPath, Action<float, long, long> onProgress, CancellationToken token)
        {
            // durl 媒体直链自身含鉴权签名，下载不附带用户登录 Cookie，并给单次读块加空闲超时防 CDN 挂死。
            using (HttpRequestMessage request = CreateRequest(url, includeCookie: false))
            using (CancellationTokenSource headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                using (HttpResponseMessage response = await mediaClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                    long downloaded = 0L;
                    byte[] buffer = new byte[65536];

                    using (Stream input = await response.Content.ReadAsStreamAsync(headerTimeout.Token).ConfigureAwait(false))
                    using (FileStream output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
                    {
                        while (true)
                        {
                            using (CancellationTokenSource chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                            {
                                chunkTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                                int read;
                                try
                                {
                                    read = await input.ReadAsync(buffer, 0, buffer.Length, chunkTimeout.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                {
                                    throw new TimeoutException("Media stream stalled for 30 seconds.");
                                }

                                if (read <= 0)
                                {
                                    break;
                                }

                                await output.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                                downloaded += read;
                                float progress = totalBytes > 0 ? Math.Min(1f, (float)downloaded / totalBytes) : -1f;
                                onProgress?.Invoke(progress, downloaded, totalBytes);
                            }
                        }

                        await output.FlushAsync(token).ConfigureAwait(false);
                    }

                    if (downloaded <= 0)
                    {
                        throw new InvalidOperationException("Downloaded video file is empty.");
                    }

                    onProgress?.Invoke(1f, downloaded, totalBytes > 0 ? totalBytes : downloaded);
                }
            }
        }

        private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
        {
            using (HttpRequestMessage request = CreateRequest(url, includeCookie: true))
            using (HttpResponseMessage response = await apiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                string payload = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                return JsonDocument.Parse(payload);
            }
        }

        private HttpRequestMessage CreateRequest(string url, bool includeCookie)
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Referer", Referer);

            if (includeCookie)
            {
                string cookie = cookieProvider?.Invoke();
                if (!string.IsNullOrEmpty(cookie) && Uri.TryCreate(url, UriKind.Absolute, out Uri uri) && BilibiliUrlParser.IsAllowedCookieHost(uri.Host))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
                }
            }

            return request;
        }

        private async Task<string> TryGetWbiMixinKeyAsync(CancellationToken token)
        {
            lock (wbiLock)
            {
                if (!string.IsNullOrEmpty(cachedMixinKey) && DateTimeOffset.UtcNow < cachedMixinExpiry)
                {
                    return cachedMixinKey;
                }
            }

            try
            {
                bool sentCookie = !string.IsNullOrEmpty(cookieProvider?.Invoke());
                using (JsonDocument doc = await GetJsonAsync("https://api.bilibili.com/x/web-interface/nav", token).ConfigureAwait(false))
                {
                    if (!doc.RootElement.TryGetProperty("data", out JsonElement data))
                    {
                        return null;
                    }

                    // 带凭证请求却返回未登录，说明凭证已在云端失效或被登出，自动清除本地加密凭证。
                    if (sentCookie
                        && data.TryGetProperty("isLogin", out JsonElement isLoginEl)
                        && isLoginEl.ValueKind == JsonValueKind.False)
                    {
                        onSessionInvalidated?.Invoke();
                    }

                    if (!data.TryGetProperty("wbi_img", out JsonElement wbiImg))
                    {
                        return null;
                    }

                    string imgKey = ExtractKeyFromUrl(GetString(wbiImg, "img_url"));
                    string subKey = ExtractKeyFromUrl(GetString(wbiImg, "sub_url"));
                    string raw = imgKey + subKey;
                    if (raw.Length < 64)
                    {
                        return null;
                    }

                    StringBuilder sb = new StringBuilder(32);
                    for (int i = 0; i < 32; i++)
                    {
                        sb.Append(raw[MixinKeyEncTab[i]]);
                    }

                    string mixin = sb.ToString();
                    lock (wbiLock)
                    {
                        cachedMixinKey = mixin;
                        cachedMixinExpiry = DateTimeOffset.UtcNow.AddMinutes(30);
                    }

                    return mixin;
                }
            }
            catch
            {
                return null;
            }
        }

        private static string ExtractKeyFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return string.Empty;
            }

            int slash = url.LastIndexOf('/');
            string file = slash >= 0 ? url.Substring(slash + 1) : url;
            int dot = file.IndexOf('.');
            return dot >= 0 ? file.Substring(0, dot) : file;
        }

        private static string BuildSignedQuery(SortedDictionary<string, string> parameters, string mixinKey)
        {
            parameters["wts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            string query = BuildQuery(parameters);
            string hash = ComputeMd5Hex(query + mixinKey);
            return query + "&w_rid=" + hash;
        }

        private static string BuildQuery(SortedDictionary<string, string> parameters)
        {
            return string.Join("&", parameters.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(SanitizeWbiValue(kv.Value))));
        }

        private static string SanitizeWbiValue(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            StringBuilder sb = new StringBuilder(value.Length);
            foreach (char ch in value)
            {
                if (ch != '!' && ch != '\'' && ch != '(' && ch != ')' && ch != '*')
                {
                    sb.Append(ch);
                }
            }

            return sb.ToString();
        }

        private static string ComputeMd5Hex(string text)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(text));
                StringBuilder sb = new StringBuilder(bytes.Length * 2);
                for (int i = 0; i < bytes.Length; i++)
                {
                    sb.Append(bytes[i].ToString("x2"));
                }

                return sb.ToString();
            }
        }

        private static BilibiliStreamInfo ParseDashStreamInfo(JsonElement rootData, int requestedQuality, MediaSourceKind sourceKind)
        {
            JsonElement data = UnwrapVideoInfo(rootData);
            if (!data.TryGetProperty("dash", out JsonElement dashEl) || dashEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!dashEl.TryGetProperty("video", out JsonElement videoArr) || videoArr.ValueKind != JsonValueKind.Array || videoArr.GetArrayLength() == 0)
            {
                return null;
            }

            List<DashTrackInfo> videos = new List<DashTrackInfo>();
            foreach (JsonElement item in videoArr.EnumerateArray())
            {
                DashTrackInfo track = ParseDashTrack(item);
                if (track != null && track.HasValidRanges && track.Id > 0)
                {
                    videos.Add(track);
                }
            }

            if (videos.Count == 0)
            {
                return null;
            }

            List<DashTrackInfo> audios = new List<DashTrackInfo>();
            if (dashEl.TryGetProperty("audio", out JsonElement audioArr) && audioArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in audioArr.EnumerateArray())
                {
                    DashTrackInfo track = ParseDashTrack(item);
                    if (track == null || !track.HasValidRanges)
                    {
                        continue;
                    }

                    // Waylith.VideoDecode 音频解封装仅支持 AAC (mp4a)，跳过非 AAC 轨。
                    if (!string.IsNullOrEmpty(track.Codecs) && !track.Codecs.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    audios.Add(track);
                }
            }

            Dictionary<int, string> descMap = BuildQualityDescriptionMap(data);
            List<int> distinctQns = videos.Select(v => v.Id).Distinct().OrderByDescending(q => q).ToList();
            List<BilibiliQualityOption> availableQualities = new List<BilibiliQualityOption>(distinctQns.Count);
            foreach (int qn in distinctQns)
            {
                string desc = descMap.TryGetValue(qn, out string mapped) && !string.IsNullOrWhiteSpace(mapped)
                    ? mapped
                    : GetFallbackQualityDescription(qn);
                availableQualities.Add(new BilibiliQualityOption(qn, desc));
            }

            int chosenQn = ChooseDashQuality(distinctQns, requestedQuality);
            DashTrackInfo chosenVideo = videos
                .Where(v => v.Id == chosenQn)
                .OrderBy(v => GetVideoCodecPriority(v.CodecId))
                .ThenByDescending(v => v.Bandwidth)
                .First();

            DashTrackInfo chosenAudio = audios
                .OrderByDescending(a => a.Bandwidth)
                .ThenByDescending(a => a.Id)
                .FirstOrDefault();

            double durationSec = GetInt32(dashEl, "duration", 0);
            if (durationSec <= 0.1)
            {
                long timelengthMs = GetInt64(data, "timelength");
                if (timelengthMs > 0)
                {
                    durationSec = timelengthMs / 1000.0;
                }
            }

            bool isPreview = GetInt32(rootData, "is_preview", 0) == 1 || GetInt32(data, "is_preview", 0) == 1;
            DashStreamInfo dashInfo = new DashStreamInfo(chosenVideo, chosenAudio, durationSec);
            return new BilibiliStreamInfo(
                chosenVideo.PrimaryUrl,
                chosenVideo.BackupUrls,
                chosenQn,
                availableQualities,
                sourceKind,
                isPreview,
                dashInfo);
        }

        private static BilibiliStreamInfo ParseDurlStreamInfo(JsonElement rootData, MediaSourceKind sourceKind = MediaSourceKind.BilibiliVideo)
        {
            JsonElement data = UnwrapVideoInfo(rootData);
            if (!data.TryGetProperty("durl", out JsonElement durl) || durl.ValueKind != JsonValueKind.Array || durl.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement first = durl[0];
            string primaryUrl = GetString(first, "url");
            if (string.IsNullOrEmpty(primaryUrl))
            {
                return null;
            }

            List<string> backups = ReadStringArray(first, "backup_url");
            int quality = GetInt32(data, "quality", 0);
            bool isPreview = GetInt32(rootData, "is_preview", 0) == 1 || GetInt32(data, "is_preview", 0) == 1;
            Dictionary<int, string> descMap = BuildQualityDescriptionMap(data);
            List<BilibiliQualityOption> qualities = new List<BilibiliQualityOption>();

            if (data.TryGetProperty("accept_quality", out JsonElement qList) && qList.ValueKind == JsonValueKind.Array)
            {
                int count = qList.GetArrayLength();
                for (int i = 0; i < count; i++)
                {
                    int qn = qList[i].ValueKind == JsonValueKind.Number ? qList[i].GetInt32() : 0;
                    if (qn <= 0)
                    {
                        continue;
                    }

                    string desc = descMap.TryGetValue(qn, out string mapped) && !string.IsNullOrWhiteSpace(mapped)
                        ? mapped
                        : GetFallbackQualityDescription(qn);
                    qualities.Add(new BilibiliQualityOption(qn, desc));
                }
            }

            return new BilibiliStreamInfo(primaryUrl, backups, quality, qualities, sourceKind, isPreview);
        }

        private static JsonElement UnwrapVideoInfo(JsonElement data)
        {
            if (data.TryGetProperty("dash", out _) || data.TryGetProperty("durl", out _))
            {
                return data;
            }

            if (data.TryGetProperty("video_info", out JsonElement videoInfo) && videoInfo.ValueKind == JsonValueKind.Object)
            {
                return videoInfo;
            }

            return data;
        }

        private static DashTrackInfo ParseDashTrack(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int id = GetInt32(item, "id", 0);
            int codecId = GetInt32(item, "codecid", 0);
            string codecs = GetString(item, "codecs");
            long bandwidth = GetInt64(item, "bandwidth");
            int width = GetInt32(item, "width", 0);
            int height = GetInt32(item, "height", 0);

            string primaryUrl = GetString(item, "baseUrl");
            if (string.IsNullOrEmpty(primaryUrl))
            {
                primaryUrl = GetString(item, "base_url");
            }

            List<string> backups = ReadStringArray(item, "backupUrl");
            if (backups.Count == 0)
            {
                backups = ReadStringArray(item, "backup_url");
            }

            long initStart = -1;
            long initEnd = -1;
            long indexStart = -1;
            long indexEnd = -1;

            JsonElement segBase = default;
            bool hasSegBase = (item.TryGetProperty("SegmentBase", out segBase) && segBase.ValueKind == JsonValueKind.Object)
                || (item.TryGetProperty("segment_base", out segBase) && segBase.ValueKind == JsonValueKind.Object);
            if (hasSegBase)
            {
                string initStr = GetString(segBase, "Initialization");
                if (string.IsNullOrEmpty(initStr)) initStr = GetString(segBase, "initialization");
                string idxStr = GetString(segBase, "indexRange");
                if (string.IsNullOrEmpty(idxStr)) idxStr = GetString(segBase, "index_range");

                TryParseRangePair(initStr, out initStart, out initEnd);
                TryParseRangePair(idxStr, out indexStart, out indexEnd);
            }

            return new DashTrackInfo(id, codecId, codecs, bandwidth, width, height, primaryUrl, backups, initStart, initEnd, indexStart, indexEnd);
        }

        private static bool TryParseRangePair(string text, out long start, out long end)
        {
            start = -1;
            end = -1;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            int dash = text.IndexOf('-');
            if (dash <= 0 || dash >= text.Length - 1)
            {
                return false;
            }

            return long.TryParse(text.Substring(0, dash).Trim(), out start)
                && long.TryParse(text.Substring(dash + 1).Trim(), out end)
                && start >= 0
                && end > start;
        }

        private static List<string> ReadStringArray(JsonElement obj, string propertyName)
        {
            List<string> result = new List<string>();
            if (obj.TryGetProperty(propertyName, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string val = item.GetString();
                        if (!string.IsNullOrEmpty(val))
                        {
                            result.Add(val);
                        }
                    }
                }
            }

            return result;
        }

        private static Dictionary<int, string> BuildQualityDescriptionMap(JsonElement data)
        {
            Dictionary<int, string> map = new Dictionary<int, string>();
            if (data.TryGetProperty("support_formats", out JsonElement formats) && formats.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement fmt in formats.EnumerateArray())
                {
                    int qn = GetInt32(fmt, "quality", 0);
                    string desc = GetString(fmt, "new_description");
                    if (string.IsNullOrEmpty(desc)) desc = GetString(fmt, "display_desc");
                    if (qn > 0 && !string.IsNullOrEmpty(desc))
                    {
                        map[qn] = desc;
                    }
                }
            }

            if (data.TryGetProperty("accept_quality", out JsonElement qList) && qList.ValueKind == JsonValueKind.Array)
            {
                bool hasDesc = data.TryGetProperty("accept_description", out JsonElement descList) && descList.ValueKind == JsonValueKind.Array;
                int count = qList.GetArrayLength();
                for (int i = 0; i < count; i++)
                {
                    int qn = qList[i].ValueKind == JsonValueKind.Number ? qList[i].GetInt32() : 0;
                    if (qn > 0 && !map.ContainsKey(qn) && hasDesc && i < descList.GetArrayLength() && descList[i].ValueKind == JsonValueKind.String)
                    {
                        map[qn] = descList[i].GetString();
                    }
                }
            }

            return map;
        }

        private static int ChooseDashQuality(List<int> descendingQns, int requestedQuality)
        {
            if (requestedQuality > 0)
            {
                if (descendingQns.Contains(requestedQuality))
                {
                    return requestedQuality;
                }

                foreach (int qn in descendingQns)
                {
                    if (qn <= requestedQuality)
                    {
                        return qn;
                    }
                }

                return descendingQns[descendingQns.Count - 1];
            }

            // 未显式指定清晰度时默认优先 1080P60 / 1080P+ / 1080P，保证首屏秒开流畅，4K/HDR/8K 可随时在清晰度菜单一键切换。
            int[] preferredDefaults = { 116, 112, 80, 74, 64, 32, 16 };
            foreach (int preferred in preferredDefaults)
            {
                if (descendingQns.Contains(preferred))
                {
                    return preferred;
                }
            }

            return descendingQns[0];
        }

        private static int GetVideoCodecPriority(int codecId)
        {
            // 优先 H.264 (7) 走 1.7 原生 Vulkan 硬解，其次 HEVC (12)、AV1 (13) 走 MediaFoundation 回退解码。
            switch (codecId)
            {
                case 7: return 0;
                case 12: return 1;
                case 13: return 2;
                default: return 3;
            }
        }

        private static string GetFallbackQualityDescription(int qn)
        {
            switch (qn)
            {
                case 127: return "8K 超高清";
                case 126: return "杜比视界";
                case 125: return "HDR 真彩";
                case 120: return "4K 超清";
                case 116: return "1080P60";
                case 112: return "1080P+";
                case 80: return "1080P";
                case 74: return "720P60";
                case 64: return "720P";
                case 32: return "480P";
                case 16: return "360P";
                default: return qn + "P";
            }
        }

        private static JsonElement ValidatePgcEnvelope(JsonElement root, string action)
        {
            int code = GetInt32(root, "code", -1);
            if (code != 0)
            {
                string message = GetString(root, "message");
                if (code == -10403)
                {
                    throw new InvalidOperationException("Bangumi restricted (VIP or region limit): " + message);
                }

                throw new InvalidOperationException(action + " failed (code " + code + "): " + message);
            }

            if (root.TryGetProperty("result", out JsonElement result) && result.ValueKind == JsonValueKind.Object)
            {
                return result;
            }

            if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object)
            {
                return data;
            }

            throw new InvalidOperationException(action + " returned empty result.");
        }

        private static JsonElement ValidateApiEnvelope(JsonElement root, string action)
        {
            int code = GetInt32(root, "code", -1);
            if (code != 0)
            {
                string message = GetString(root, "message");
                throw new InvalidOperationException(action + " failed (code " + code + "): " + message);
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(action + " returned empty data.");
            }

            return data;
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

        private static long GetInt64(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long value)
                ? value
                : 0L;
        }
    }
}
