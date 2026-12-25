using System.Collections.Generic;

namespace NivarianBilibiliUplink
{
    public enum MediaSourceKind
    {
        BilibiliVideo,
        BilibiliBangumi,
        YouTube
    }

    public sealed class BilibiliVideoRef
    {
        public MediaSourceKind SourceKind { get; }
        public string Bvid { get; }
        public long? Aid { get; }
        public long? EpId { get; }
        public long? SeasonId { get; }
        public string YouTubeVideoId { get; }
        public int Page { get; }
        public bool HasExplicitPage { get; }
        public string ShortUrl { get; }

        public bool IsShortUrl => !string.IsNullOrEmpty(ShortUrl);

        public BilibiliVideoRef(
            string bvid,
            long? aid,
            int page,
            string shortUrl = null,
            bool hasExplicitPage = false,
            MediaSourceKind sourceKind = MediaSourceKind.BilibiliVideo,
            long? epId = null,
            long? seasonId = null,
            string youTubeVideoId = null)
        {
            SourceKind = sourceKind;
            Bvid = bvid;
            Aid = aid;
            EpId = epId;
            SeasonId = seasonId;
            YouTubeVideoId = youTubeVideoId;
            Page = page < 1 ? 1 : page;
            HasExplicitPage = hasExplicitPage;
            ShortUrl = shortUrl;
        }
    }

    public sealed class BilibiliVideoPage
    {
        public int Page { get; }
        public long Cid { get; }
        public long EpId { get; }
        public string Bvid { get; }
        public string PartTitle { get; }
        public int DurationSeconds { get; }
        public string Badge { get; }

        public BilibiliVideoPage(
            int page,
            long cid,
            string partTitle,
            int durationSeconds,
            long epId = 0L,
            string bvid = null,
            string badge = null)
        {
            Page = page;
            Cid = cid;
            EpId = epId;
            Bvid = bvid ?? string.Empty;
            PartTitle = partTitle ?? string.Empty;
            DurationSeconds = durationSeconds;
            Badge = badge ?? string.Empty;
        }
    }

    public sealed class BilibiliVideoInfo
    {
        public MediaSourceKind SourceKind { get; }
        public string Bvid { get; }
        public long Aid { get; }
        public long SeasonId { get; }
        public string YouTubeVideoId { get; }
        public string Title { get; }
        public string Author { get; }
        public IReadOnlyList<BilibiliVideoPage> Pages { get; }

        public BilibiliVideoInfo(
            string bvid,
            long aid,
            string title,
            string author,
            IReadOnlyList<BilibiliVideoPage> pages,
            MediaSourceKind sourceKind = MediaSourceKind.BilibiliVideo,
            long seasonId = 0L,
            string youTubeVideoId = null)
        {
            SourceKind = sourceKind;
            Bvid = bvid ?? string.Empty;
            Aid = aid;
            SeasonId = seasonId;
            YouTubeVideoId = youTubeVideoId ?? string.Empty;
            Title = title ?? string.Empty;
            Author = author ?? string.Empty;
            Pages = pages;
        }
    }

    public sealed class BilibiliQualityOption
    {
        public int Qn { get; }
        public string Description { get; }

        public BilibiliQualityOption(int qn, string description)
        {
            Qn = qn;
            Description = description ?? (qn + "P");
        }
    }

    public sealed class DashTrackInfo
    {
        public int Id { get; }
        public int CodecId { get; }
        public string Codecs { get; }
        public long Bandwidth { get; }
        public int Width { get; }
        public int Height { get; }
        public string PrimaryUrl { get; }
        public IReadOnlyList<string> BackupUrls { get; }
        public long InitRangeStart { get; }
        public long InitRangeEnd { get; }
        public long IndexRangeStart { get; }
        public long IndexRangeEnd { get; }

        public bool HasValidRanges =>
            !string.IsNullOrEmpty(PrimaryUrl)
            && InitRangeStart >= 0
            && InitRangeEnd > InitRangeStart
            && IndexRangeStart >= 0
            && IndexRangeEnd > IndexRangeStart;

        public DashTrackInfo(
            int id,
            int codecId,
            string codecs,
            long bandwidth,
            int width,
            int height,
            string primaryUrl,
            IReadOnlyList<string> backupUrls,
            long initRangeStart,
            long initRangeEnd,
            long indexRangeStart,
            long indexRangeEnd)
        {
            Id = id;
            CodecId = codecId;
            Codecs = codecs ?? string.Empty;
            Bandwidth = bandwidth;
            Width = width;
            Height = height;
            PrimaryUrl = primaryUrl ?? string.Empty;
            BackupUrls = backupUrls ?? System.Array.Empty<string>();
            InitRangeStart = initRangeStart;
            InitRangeEnd = initRangeEnd;
            IndexRangeStart = indexRangeStart;
            IndexRangeEnd = indexRangeEnd;
        }
    }

    public sealed class DashStreamInfo
    {
        public DashTrackInfo VideoTrack { get; }
        public DashTrackInfo AudioTrack { get; }
        public double DurationSeconds { get; }

        public DashStreamInfo(DashTrackInfo videoTrack, DashTrackInfo audioTrack, double durationSeconds)
        {
            VideoTrack = videoTrack;
            AudioTrack = audioTrack;
            DurationSeconds = durationSeconds;
        }
    }

    public sealed class BilibiliStreamInfo
    {
        public MediaSourceKind SourceKind { get; }
        public string PrimaryUrl { get; }
        public IReadOnlyList<string> BackupUrls { get; }
        public int Quality { get; }
        public IReadOnlyList<BilibiliQualityOption> AvailableQualities { get; }
        public bool IsPreview { get; }
        public DashStreamInfo Dash { get; }

        public bool IsDash => Dash != null && Dash.VideoTrack != null;

        public BilibiliStreamInfo(
            string primaryUrl,
            IReadOnlyList<string> backupUrls,
            int quality,
            IReadOnlyList<BilibiliQualityOption> availableQualities,
            MediaSourceKind sourceKind = MediaSourceKind.BilibiliVideo,
            bool isPreview = false,
            DashStreamInfo dash = null)
        {
            SourceKind = sourceKind;
            PrimaryUrl = primaryUrl;
            BackupUrls = backupUrls;
            Quality = quality;
            AvailableQualities = availableQualities;
            IsPreview = isPreview;
            Dash = dash;
        }
    }
}
