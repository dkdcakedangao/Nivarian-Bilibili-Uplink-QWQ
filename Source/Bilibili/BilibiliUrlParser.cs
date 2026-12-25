using System;
using System.Text.RegularExpressions;

namespace NivarianBilibiliUplink
{
    public static class BilibiliUrlParser
    {
        private static readonly Regex BvidRegex = new Regex(@"(?:^|[^A-Za-z0-9])(BV[1-9A-HJ-NP-Za-km-z]{10})(?:$|[^A-Za-z0-9])", RegexOptions.Compiled);
        private static readonly Regex AidRegex = new Regex(@"(?:^|[^A-Za-z0-9])[Aa][Vv](\d+)(?:$|[^A-Za-z0-9])", RegexOptions.Compiled);
        private static readonly Regex EpRegex = new Regex(@"(?:^|[^A-Za-z0-9])[Ee][Pp](\d+)(?:$|[^A-Za-z0-9])", RegexOptions.Compiled);
        private static readonly Regex SeasonRegex = new Regex(@"(?:^|[^A-Za-z0-9])[Ss][Ss](\d+)(?:$|[^A-Za-z0-9])", RegexOptions.Compiled);
        private static readonly Regex PageQueryRegex = new Regex(@"(?:[?&])p=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex YouTubeIdRegex = new Regex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled);
        private static readonly Regex YouTubeQueryVRegex = new Regex(@"(?:[?&])v=([A-Za-z0-9_-]{11})(?:$|[^A-Za-z0-9_-])", RegexOptions.Compiled);

        public static bool TryParse(string rawInput, out BilibiliVideoRef result, out string error)
        {
            result = null;
            error = null;

            if (string.IsNullOrWhiteSpace(rawInput))
            {
                error = "URL is empty.";
                return false;
            }

            string trimmed = rawInput.Trim();
            int? explicitPage = ExtractExplicitPage(trimmed);
            int page = explicitPage ?? 1;

            if (TryNormalizeUri(trimmed, out Uri uri))
            {
                if (IsYouTubeHost(uri.Host))
                {
                    if (TryExtractYouTubeVideoId(uri, out string ytId))
                    {
                        result = new BilibiliVideoRef(
                            bvid: null,
                            aid: null,
                            page: 1,
                            sourceKind: MediaSourceKind.YouTube,
                            youTubeVideoId: ytId);
                        return true;
                    }

                    error = "No valid YouTube video ID found in URL.";
                    return false;
                }

                if (!IsAllowedBilibiliInputHost(uri.Host))
                {
                    error = "Unsupported host: " + uri.Host;
                    return false;
                }

                if (IsShortHost(uri.Host))
                {
                    result = new BilibiliVideoRef(null, null, page, uri.AbsoluteUri, explicitPage.HasValue);
                    return true;
                }

                string pathAndQuery = uri.AbsolutePath + uri.Query;
                if (TryExtractBangumiId(pathAndQuery, out long? epId, out long? seasonId))
                {
                    result = new BilibiliVideoRef(
                        bvid: null,
                        aid: null,
                        page: 1,
                        sourceKind: MediaSourceKind.BilibiliBangumi,
                        epId: epId,
                        seasonId: seasonId);
                    return true;
                }

                if (TryExtractVideoId(pathAndQuery, out string bvid, out long? aid))
                {
                    result = new BilibiliVideoRef(bvid, aid, page, null, explicitPage.HasValue);
                    return true;
                }

                error = "No BV, av, ep, or ss ID found in URL.";
                return false;
            }

            if (TryExtractBangumiId(trimmed, out long? rawEpId, out long? rawSeasonId))
            {
                result = new BilibiliVideoRef(
                    bvid: null,
                    aid: null,
                    page: 1,
                    sourceKind: MediaSourceKind.BilibiliBangumi,
                    epId: rawEpId,
                    seasonId: rawSeasonId);
                return true;
            }

            if (TryExtractVideoId(trimmed, out string rawBvid, out long? rawAid))
            {
                result = new BilibiliVideoRef(rawBvid, rawAid, page, null, explicitPage.HasValue);
                return true;
            }

            error = "Invalid Bilibili or YouTube URL.";
            return false;
        }

        // 严格限定 B 站登录 Cookie 仅发往 B 站主站/API 域，绝不发往 YouTube、媒体 CDN 或第三方域。
        public static bool IsAllowedCookieHost(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }

            return host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsAllowedInputHost(string host)
        {
            return IsAllowedBilibiliInputHost(host) || IsYouTubeHost(host);
        }

        private static bool IsAllowedBilibiliInputHost(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }

            return IsShortHost(host)
                || host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsYouTubeHost(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }

            return host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
                || host.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsShortHost(string host)
        {
            return host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase)
                || host.Equals("bili2233.cn", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryNormalizeUri(string text, out Uri uri)
        {
            uri = null;
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.TryCreate(text, UriKind.Absolute, out uri);
            }

            if (text.Contains(".") && text.Contains("/"))
            {
                return Uri.TryCreate("https://" + text, UriKind.Absolute, out uri);
            }

            return false;
        }

        private static bool TryExtractVideoId(string text, out string bvid, out long? aid)
        {
            bvid = null;
            aid = null;

            Match bvMatch = BvidRegex.Match(text);
            if (bvMatch.Success)
            {
                bvid = bvMatch.Groups[1].Value;
                return true;
            }

            Match avMatch = AidRegex.Match(text);
            if (avMatch.Success && long.TryParse(avMatch.Groups[1].Value, out long parsedAid) && parsedAid > 0)
            {
                aid = parsedAid;
                return true;
            }

            return false;
        }

        private static bool TryExtractBangumiId(string text, out long? epId, out long? seasonId)
        {
            epId = null;
            seasonId = null;

            Match epMatch = EpRegex.Match(text);
            if (epMatch.Success && long.TryParse(epMatch.Groups[1].Value, out long parsedEp) && parsedEp > 0)
            {
                epId = parsedEp;
                return true;
            }

            Match ssMatch = SeasonRegex.Match(text);
            if (ssMatch.Success && long.TryParse(ssMatch.Groups[1].Value, out long parsedSs) && parsedSs > 0)
            {
                seasonId = parsedSs;
                return true;
            }

            return false;
        }

        private static bool TryExtractYouTubeVideoId(Uri uri, out string videoId)
        {
            videoId = null;
            string host = uri.Host;

            if (host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                string firstSeg = GetPathSegment(uri.AbsolutePath, 0);
                if (IsValidYouTubeId(firstSeg))
                {
                    videoId = firstSeg;
                    return true;
                }

                return false;
            }

            Match qMatch = YouTubeQueryVRegex.Match(uri.Query ?? string.Empty);
            if (qMatch.Success && IsValidYouTubeId(qMatch.Groups[1].Value))
            {
                videoId = qMatch.Groups[1].Value;
                return true;
            }

            string seg0 = GetPathSegment(uri.AbsolutePath, 0);
            string seg1 = GetPathSegment(uri.AbsolutePath, 1);
            if ((seg0.Equals("shorts", StringComparison.OrdinalIgnoreCase)
                || seg0.Equals("embed", StringComparison.OrdinalIgnoreCase)
                || seg0.Equals("live", StringComparison.OrdinalIgnoreCase)
                || seg0.Equals("v", StringComparison.OrdinalIgnoreCase))
                && IsValidYouTubeId(seg1))
            {
                videoId = seg1;
                return true;
            }

            return false;
        }

        private static string GetPathSegment(string path, int index)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            string[] parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            return index >= 0 && index < parts.Length ? parts[index] : string.Empty;
        }

        private static bool IsValidYouTubeId(string candidate)
        {
            return !string.IsNullOrEmpty(candidate) && YouTubeIdRegex.IsMatch(candidate);
        }

        private static int? ExtractExplicitPage(string text)
        {
            Match match = PageQueryRegex.Match(text);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int page) && page >= 1)
            {
                return page;
            }

            return null;
        }
    }
}
