using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NivarianBilibiliUplink
{
    internal sealed class YouTubeResolvedVideo
    {
        public BilibiliVideoInfo Info { get; }
        public Dictionary<int, string> StreamUrlsByQuality { get; }
        public IReadOnlyList<BilibiliQualityOption> AvailableQualities { get; }
        public int BestQuality { get; }
        public DateTimeOffset ResolvedAtUtc { get; }

        public bool IsExpired => DateTimeOffset.UtcNow - ResolvedAtUtc > TimeSpan.FromMinutes(15);

        public YouTubeResolvedVideo(
            BilibiliVideoInfo info,
            Dictionary<int, string> streamUrlsByQuality,
            IReadOnlyList<BilibiliQualityOption> availableQualities,
            int bestQuality)
        {
            Info = info;
            StreamUrlsByQuality = streamUrlsByQuality;
            AvailableQualities = availableQualities;
            BestQuality = bestQuality;
            ResolvedAtUtc = DateTimeOffset.UtcNow;
        }

        public BilibiliStreamInfo BuildStreamInfo(int requestedQuality)
        {
            int targetQn = requestedQuality > 0 && StreamUrlsByQuality.ContainsKey(requestedQuality)
                ? requestedQuality
                : BestQuality;

            if (!StreamUrlsByQuality.TryGetValue(targetQn, out string primaryUrl))
            {
                KeyValuePair<int, string> first = StreamUrlsByQuality.First();
                targetQn = first.Key;
                primaryUrl = first.Value;
            }

            return new BilibiliStreamInfo(
                primaryUrl,
                Array.Empty<string>(),
                targetQn,
                AvailableQualities,
                MediaSourceKind.YouTube,
                isPreview: false);
        }
    }

    // YouTube 混合解析器：优先调用本机可选 yt-dlp.exe 稳定解析直链，未安装或失败则自动回退纯内置 Innertube API。
    // 与 B 站认证完全隔离，绝不发送任何 B 站 Cookie 或 Referer。
    internal sealed class YouTubeClient
    {
        private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private readonly HttpClient apiClient;
        private readonly HttpClient mediaClient;

        public YouTubeClient()
        {
            apiClient = CreateClient(TimeSpan.FromSeconds(25));
            mediaClient = CreateClient(Timeout.InfiniteTimeSpan);
        }

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            HttpClientHandler handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                UseCookies = false
            };

            HttpClient client = new HttpClient(handler)
            {
                Timeout = timeout
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            return client;
        }

        public static string ResolveYtDlpExecutable(string configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                string trimmed = configuredPath.Trim().Trim('"');
                if (File.Exists(trimmed) && IsSafeYtDlpFileName(trimmed))
                {
                    return trimmed;
                }
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv))
            {
                return null;
            }

            string[] candidates = OperatingSystem.IsWindows()
                ? new[] { "yt-dlp.exe", "yt-dlp" }
                : new[] { "yt-dlp" };

            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                foreach (string name in candidates)
                {
                    try
                    {
                        string full = Path.Combine(dir.Trim(), name);
                        if (File.Exists(full))
                        {
                            return full;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            return null;
        }

        private static bool IsSafeYtDlpFileName(string fullPath)
        {
            string file = Path.GetFileName(fullPath);
            return !string.IsNullOrEmpty(file)
                && file.IndexOf("yt-dlp", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public async Task<YouTubeResolvedVideo> ResolveVideoAsync(string videoId, string configuredYtDlpPath, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(videoId))
            {
                throw new InvalidOperationException("YouTube video ID is empty.");
            }

            Exception ytDlpError = null;
            string ytDlpExe = ResolveYtDlpExecutable(configuredYtDlpPath);
            if (!string.IsNullOrEmpty(ytDlpExe))
            {
                try
                {
                    YouTubeResolvedVideo fromYtDlp = await ResolveViaYtDlpAsync(ytDlpExe, videoId, token).ConfigureAwait(false);
                    if (fromYtDlp != null)
                    {
                        return fromYtDlp;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    ytDlpError = error;
                }
            }

            try
            {
                YouTubeResolvedVideo fromInnertube = await ResolveViaInnertubeAsync(videoId, token).ConfigureAwait(false);
                if (fromInnertube != null)
                {
                    return fromInnertube;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception innertubeError)
            {
                string detail = ytDlpError != null
                    ? "yt-dlp: " + ytDlpError.Message + " | Innertube: " + innertubeError.Message
                    : innertubeError.Message + " (可在 Mod 选项配置本机 yt-dlp.exe 提高兼容性)";
                throw new InvalidOperationException(detail);
            }

            throw ytDlpError ?? new InvalidOperationException("No playable YouTube MP4 stream found.");
        }

        public async Task<string> DownloadToTempMp4Async(BilibiliStreamInfo stream, Action<float, long, long> onProgress, CancellationToken token)
        {
            if (string.IsNullOrEmpty(stream.PrimaryUrl))
            {
                throw new InvalidOperationException("YouTube stream URL is empty.");
            }

            string partPath = BilibiliTempCache.CreatePartFilePath();
            try
            {
                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, stream.PrimaryUrl))
                using (CancellationTokenSource headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                    headerTimeout.CancelAfter(TimeSpan.FromSeconds(30));

                    using (HttpResponseMessage response = await mediaClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                        long downloaded = 0L;
                        byte[] buffer = new byte[65536];

                        using (Stream input = await response.Content.ReadAsStreamAsync(headerTimeout.Token).ConfigureAwait(false))
                        using (FileStream output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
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
                                        throw new TimeoutException("YouTube stream stalled for 30 seconds.");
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
                            throw new InvalidOperationException("Downloaded YouTube video file is empty.");
                        }

                        onProgress?.Invoke(1f, downloaded, totalBytes > 0 ? totalBytes : downloaded);
                    }
                }

                return BilibiliTempCache.PromoteToMp4(partPath);
            }
            catch
            {
                BilibiliTempCache.DeleteFileSafe(partPath);
                throw;
            }
        }

        private static async Task<YouTubeResolvedVideo> ResolveViaYtDlpAsync(string exePath, string videoId, CancellationToken token)
        {
            string canonicalUrl = "https://www.youtube.com/watch?v=" + videoId;
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--dump-single-json");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(canonicalUrl);

            using (Process process = new Process { StartInfo = psi })
            using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                if (!process.Start())
                {
                    throw new InvalidOperationException("Failed to start yt-dlp process.");
                }

                using (timeoutCts.Token.Register(() => TryKillProcess(process)))
                {
                    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                    try
                    {
                        await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException("yt-dlp timed out after 30 seconds.");
                    }

                    string stdout = await stdoutTask.ConfigureAwait(false);
                    string stderr = await stderrTask.ConfigureAwait(false);

                    if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                    {
                        string reason = string.IsNullOrWhiteSpace(stderr) ? ("exit " + process.ExitCode) : stderr.Trim();
                        if (reason.Length > 180) reason = reason.Substring(0, 180);
                        throw new InvalidOperationException(reason);
                    }

                    using (JsonDocument doc = JsonDocument.Parse(stdout))
                    {
                        return ParseYtDlpJson(doc.RootElement, videoId);
                    }
                }
            }
        }

        private static YouTubeResolvedVideo ParseYtDlpJson(JsonElement root, string videoId)
        {
            string title = GetString(root, "title");
            string author = GetString(root, "uploader");
            if (string.IsNullOrEmpty(author))
            {
                author = GetString(root, "channel");
            }

            int duration = GetInt32(root, "duration", 0);
            Dictionary<int, (string url, bool isAvc)> byHeight = new Dictionary<int, (string, bool)>();

            if (root.TryGetProperty("formats", out JsonElement formats) && formats.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement fmt in formats.EnumerateArray())
                {
                    string ext = GetString(fmt, "ext");
                    string vcodec = GetString(fmt, "vcodec");
                    string acodec = GetString(fmt, "acodec");
                    string protocol = GetString(fmt, "protocol");
                    string url = GetString(fmt, "url");

                    if (string.IsNullOrEmpty(url)) continue;
                    if (!ext.Equals("mp4", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(vcodec) || vcodec.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(acodec) || acodec.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrEmpty(protocol)
                        && !protocol.Equals("https", StringComparison.OrdinalIgnoreCase)
                        && !protocol.Equals("http", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int height = GetInt32(fmt, "height", 360);
                    if (height <= 0) height = 360;
                    bool isAvc = vcodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase);

                    if (!byHeight.TryGetValue(height, out var existing) || (isAvc && !existing.isAvc))
                    {
                        byHeight[height] = (url, isAvc);
                    }
                }
            }

            if (byHeight.Count == 0)
            {
                throw new InvalidOperationException("yt-dlp found no progressive MP4 stream.");
            }

            return BuildResolvedVideo(videoId, title, author, duration, byHeight.ToDictionary(kv => kv.Key, kv => kv.Value.url));
        }

        private async Task<YouTubeResolvedVideo> ResolveViaInnertubeAsync(string videoId, CancellationToken token)
        {
            var clients = new[]
            {
                new { Name = "IOS", Version = "19.29.1", UserAgent = "com.google.ios.youtube/19.29.1 (iPhone16,2; U; CPU iOS 17_5_1 like Mac OS X;)" },
                new { Name = "ANDROID_VR", Version = "1.56.21", UserAgent = "com.google.android.apps.youtube.vr.oculus/1.56.21 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip" }
            };

            Exception lastError = null;
            foreach (var clientSpec in clients)
            {
                try
                {
                    string body = JsonSerializer.Serialize(new
                    {
                        videoId = videoId,
                        contentCheckOk = true,
                        racyCheckOk = true,
                        context = new
                        {
                            client = new
                            {
                                clientName = clientSpec.Name,
                                clientVersion = clientSpec.Version,
                                hl = "zh-CN",
                                gl = "US"
                            }
                        }
                    });

                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false"))
                    {
                        request.Headers.TryAddWithoutValidation("User-Agent", clientSpec.UserAgent);
                        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        using (HttpResponseMessage response = await apiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                        {
                            response.EnsureSuccessStatusCode();
                            string payload = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                            using (JsonDocument doc = JsonDocument.Parse(payload))
                            {
                                YouTubeResolvedVideo parsed = ParseInnertubeJson(doc.RootElement, videoId);
                                if (parsed != null)
                                {
                                    return parsed;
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

            throw lastError ?? new InvalidOperationException("YouTube Innertube returned no direct MP4 stream.");
        }

        private static YouTubeResolvedVideo ParseInnertubeJson(JsonElement root, string videoId)
        {
            if (root.TryGetProperty("playabilityStatus", out JsonElement playability))
            {
                string status = GetString(playability, "status");
                if (!status.Equals("OK", StringComparison.OrdinalIgnoreCase))
                {
                    string reason = GetString(playability, "reason");
                    throw new InvalidOperationException("YouTube playability " + status + ": " + reason);
                }
            }

            string title = string.Empty;
            string author = string.Empty;
            int duration = 0;
            if (root.TryGetProperty("videoDetails", out JsonElement details))
            {
                title = GetString(details, "title");
                author = GetString(details, "author");
                if (int.TryParse(GetString(details, "lengthSeconds"), out int len))
                {
                    duration = len;
                }
            }

            Dictionary<int, string> byHeight = new Dictionary<int, string>();
            if (root.TryGetProperty("streamingData", out JsonElement streaming)
                && streaming.TryGetProperty("formats", out JsonElement formats)
                && formats.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement fmt in formats.EnumerateArray())
                {
                    string mime = GetString(fmt, "mimeType");
                    string url = GetString(fmt, "url");
                    if (string.IsNullOrEmpty(url)) continue;
                    if (mime.IndexOf("video/mp4", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    int height = GetInt32(fmt, "height", 360);
                    if (height <= 0) height = 360;
                    if (!byHeight.ContainsKey(height))
                    {
                        byHeight[height] = url;
                    }
                }
            }

            if (byHeight.Count == 0)
            {
                return null;
            }

            return BuildResolvedVideo(videoId, title, author, duration, byHeight);
        }

        private static YouTubeResolvedVideo BuildResolvedVideo(
            string videoId,
            string title,
            string author,
            int duration,
            Dictionary<int, string> streamUrlsByHeight)
        {
            List<int> orderedHeights = streamUrlsByHeight.Keys.OrderByDescending(h => h).ToList();
            List<BilibiliQualityOption> qualities = orderedHeights
                .Select(h => new BilibiliQualityOption(h, h + "P"))
                .ToList();
            int bestQuality = orderedHeights[0];

            BilibiliVideoPage singlePage = new BilibiliVideoPage(1, 0L, title, duration);
            BilibiliVideoInfo info = new BilibiliVideoInfo(
                bvid: string.Empty,
                aid: 0L,
                title: string.IsNullOrEmpty(title) ? ("YouTube " + videoId) : title,
                author: author,
                pages: new[] { singlePage },
                sourceKind: MediaSourceKind.YouTube,
                youTubeVideoId: videoId);

            return new YouTubeResolvedVideo(info, streamUrlsByHeight, qualities, bestQuality);
        }

        private static void TryKillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }

        private static string GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
                ? (prop.GetString() ?? string.Empty)
                : string.Empty;
        }

        private static int GetInt32(JsonElement element, string name, int fallback)
        {
            if (element.TryGetProperty(name, out JsonElement prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int value))
                {
                    return value;
                }

                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d))
                {
                    return (int)Math.Round(d);
                }
            }

            return fallback;
        }
    }
}
