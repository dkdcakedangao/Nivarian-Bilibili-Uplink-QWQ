using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Verse;
using Waylith.VideoDecode;

namespace NivarianBilibiliUplink
{
    public enum BilibiliPlaybackState
    {
        Idle,
        Resolving,
        Downloading,
        Preparing,
        Buffering,
        Playing,
        Paused,
        Error
    }

    public sealed class BilibiliPlaybackController
    {
        public static readonly BilibiliPlaybackController Instance = new BilibiliPlaybackController();
        public static readonly float[] SpeedPresets = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f };

        private readonly BilibiliClient client;
        private readonly YouTubeClient youTubeClient = new YouTubeClient();
        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private readonly object pendingFilesLock = new object();
        private readonly HashSet<string> pendingTempFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private volatile YouTubeResolvedVideo currentYouTubeVideo;
        private VideoPlayer player;
        private RenderTexture renderTexture;
        private string currentTempFile;
        private CancellationTokenSource loadCts;
        private long loadGeneration;
        private Game boundGame;
        private bool sceneHooked;

        // DASH 边看边缓存流式会话与双播放器预热接力状态
        private DashStreamSession dashSession;
        private int activeSliceIndex = -1;
        private double activeSliceStartSec;
        private VideoPlayer prewarmedPlayer;
        private int prewarmedSliceIndex = -1;
        private int bufferingTargetSlice = -1;
        private double? bufferingResumeTime;
        private bool bufferingResumePaused;

        private double? pendingSeekTarget;
        private double pendingSeekBaseTime;
        private double pendingSeekIssuedRealtime;
        private bool pendingSeekAwaitingFrame;

        private volatile float downloadProgress;
        private long downloadedBytes;
        private long totalBytes = -1L;

        public BilibiliPlaybackState State { get; private set; } = BilibiliPlaybackState.Idle;
        public BilibiliVideoInfo CurrentVideo { get; private set; }
        public int CurrentPageIndex { get; private set; }
        public int CurrentQuality { get; private set; }
        public IReadOnlyList<BilibiliQualityOption> AvailableQualities { get; private set; } = Array.Empty<BilibiliQualityOption>();
        public string ErrorMessage { get; private set; }
        public string NoticeMessage { get; private set; }
        public bool IsSwitchingQuality { get; private set; }
        public bool IsMuted { get; private set; }
        public float Volume { get; private set; } = 0.8f;
        public float PlaybackSpeed { get; private set; } = 1f;

        public RenderTexture VideoTexture => renderTexture;
        public float DownloadProgress => downloadProgress;
        public long DownloadedBytes => Interlocked.Read(ref downloadedBytes);
        public long TotalBytes => Interlocked.Read(ref totalBytes);
        public bool IsStreamingMode => dashSession != null;
        public bool IsBuffering => State == BilibiliPlaybackState.Buffering;
        public bool IsDashInitialBuffering { get; private set; }
        public bool WillPlayWhenReady => State == BilibiliPlaybackState.Playing || (State == BilibiliPlaybackState.Buffering && !bufferingResumePaused);

        public float BufferSliceProgress
        {
            get
            {
                if (dashSession == null)
                {
                    return downloadProgress;
                }

                return Mathf.Clamp01(dashSession.ActiveDownloadProgress);
            }
        }

        public double BufferedTime
        {
            get
            {
                if (dashSession != null)
                {
                    int fromSlice = bufferingTargetSlice >= 0 ? bufferingTargetSlice : Math.Max(0, activeSliceIndex);
                    return dashSession.GetBufferedUntilSeconds(fromSlice);
                }

                return HasActiveMedia ? Duration : 0.0;
            }
        }

        public double CurrentTime
        {
            get
            {
                if (pendingSeekTarget.HasValue)
                {
                    return pendingSeekTarget.Value;
                }

                if (State == BilibiliPlaybackState.Buffering && bufferingResumeTime.HasValue)
                {
                    return bufferingResumeTime.Value;
                }

                double local = player != null && player.IsPrepared ? player.Time : 0.0;
                return dashSession != null ? (activeSliceStartSec + local) : local;
            }
        }

        public double Duration
        {
            get
            {
                if (dashSession != null && dashSession.TotalDuration > 0.1)
                {
                    return dashSession.TotalDuration;
                }

                return player != null && player.IsPrepared ? player.Length : CurrentPageDuration;
            }
        }

        public int VideoWidth => player != null && player.IsPrepared ? player.Width : (renderTexture != null ? renderTexture.width : 0);
        public int VideoHeight => player != null && player.IsPrepared ? player.Height : (renderTexture != null ? renderTexture.height : 0);
        public bool IsPlaying => State == BilibiliPlaybackState.Playing;
        public bool IsPaused => State == BilibiliPlaybackState.Paused;
        public bool IsLoading => State == BilibiliPlaybackState.Resolving || State == BilibiliPlaybackState.Downloading || State == BilibiliPlaybackState.Preparing || IsSwitchingQuality;
        public bool HasActiveMedia => State == BilibiliPlaybackState.Playing || State == BilibiliPlaybackState.Paused || State == BilibiliPlaybackState.Preparing || State == BilibiliPlaybackState.Buffering;

        public event Action PlaybackEnded;
        public event Action FrameTick;

        private double CurrentPageDuration
        {
            get
            {
                if (CurrentVideo == null || CurrentVideo.Pages == null || CurrentPageIndex < 0 || CurrentPageIndex >= CurrentVideo.Pages.Count)
                {
                    return 0.0;
                }

                return CurrentVideo.Pages[CurrentPageIndex].DurationSeconds;
            }
        }

        private BilibiliPlaybackController()
        {
            client = new BilibiliClient(
                cookieProvider: () => BilibiliAuthManager.Instance.GetCookieHeader(),
                onSessionInvalidated: () => BilibiliAuthManager.Instance.InvalidateExpiredSession());
            BilibiliAuthManager.Instance.AuthStateChanged += () => client.InvalidateWbiCache();
        }

        internal void EnsureInitialized(Game game)
        {
            BilibiliTempCache.EnsureInitialized();
            if (!sceneHooked)
            {
                SceneManager.activeSceneChanged += OnActiveSceneChanged;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
                sceneHooked = true;
            }

            if (boundGame != null && boundGame != game)
            {
                StopAndClear();
            }

            boundGame = game;
            SyncFromSettings();
        }

        private void SyncFromSettings()
        {
            if (BilibiliUplinkMod.Settings != null)
            {
                Volume = Mathf.Clamp01(BilibiliUplinkMod.Settings.Volume);
                PlaybackSpeed = Mathf.Clamp(BilibiliUplinkMod.Settings.PlaybackSpeed, 0.5f, 2f);
            }
        }

        public void LoadUrl(string rawInput)
        {
            EnsureInitialized(Current.Game);
            CancelPendingLoad();
            DeleteAllPendingTempFiles();
            StopAllPlaybackAndCleanup();

            CurrentVideo = null;
            currentYouTubeVideo = null;
            CurrentPageIndex = 0;
            CurrentQuality = 0;
            AvailableQualities = Array.Empty<BilibiliQualityOption>();
            ErrorMessage = null;
            NoticeMessage = null;
            IsSwitchingQuality = false;
            ResetDownloadProgress();
            State = BilibiliPlaybackState.Resolving;

            long generation = Interlocked.Increment(ref loadGeneration);
            CancellationTokenSource cts = new CancellationTokenSource();
            loadCts = cts;
            CancellationToken token = cts.Token;
            string ytDlpPath = BilibiliUplinkMod.Settings?.YtDlpPath;

            Task.Run(async () =>
            {
                try
                {
                    BilibiliVideoRef videoRef = await client.ResolveInputAsync(rawInput, token).ConfigureAwait(false);
                    if (videoRef.SourceKind == MediaSourceKind.YouTube)
                    {
                        await FetchAndDownloadYouTubeAsync(videoRef.YouTubeVideoId, ytDlpPath, requestedQuality: 0, keepCurrentPlayback: false, generation, token).ConfigureAwait(false);
                        return;
                    }

                    BilibiliVideoInfo info = await client.FetchVideoInfoAsync(videoRef, token).ConfigureAwait(false);
                    int pageIdx = FindPageIndex(info, videoRef);
                    BilibiliVideoPage page = info.Pages[pageIdx];

                    EnqueueMainThread(() =>
                    {
                        if (generation != Interlocked.Read(ref loadGeneration)) return;
                        CurrentVideo = info;
                        CurrentPageIndex = pageIdx;
                    });

                    await FetchAndStartBilibiliPageAsync(info, page, requestedQuality: 0, keepCurrentPlayback: false, generation, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception error)
                {
                    EnqueueError(generation, error, keepCurrentPlayback: false);
                }
            }, token);
        }

        public void SelectPage(int pageIndex)
        {
            BilibiliVideoInfo video = CurrentVideo;
            if (video == null || video.Pages == null || pageIndex < 0 || pageIndex >= video.Pages.Count)
            {
                return;
            }

            if (pageIndex == CurrentPageIndex && HasActiveMedia)
            {
                return;
            }

            CancelPendingLoad();
            DeleteAllPendingTempFiles();
            StopAllPlaybackAndCleanup();
            CurrentPageIndex = pageIndex;
            ErrorMessage = null;
            NoticeMessage = null;
            IsSwitchingQuality = false;
            ResetDownloadProgress();
            State = BilibiliPlaybackState.Resolving;

            long generation = Interlocked.Increment(ref loadGeneration);
            CancellationTokenSource cts = new CancellationTokenSource();
            loadCts = cts;
            CancellationToken token = cts.Token;
            BilibiliVideoPage targetPage = video.Pages[pageIndex];
            int targetQuality = CurrentQuality;

            Task.Run(async () =>
            {
                try
                {
                    await FetchAndStartBilibiliPageAsync(video, targetPage, targetQuality, keepCurrentPlayback: false, generation, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception error)
                {
                    EnqueueError(generation, error, keepCurrentPlayback: false);
                }
            }, token);
        }

        public void SelectQuality(int qn)
        {
            BilibiliVideoInfo video = CurrentVideo;
            if (video == null || video.Pages == null || CurrentPageIndex < 0 || CurrentPageIndex >= video.Pages.Count)
            {
                return;
            }

            if (qn <= 0 || (qn == CurrentQuality && HasActiveMedia))
            {
                return;
            }

            bool keepPlayback = HasActiveMedia && (dashSession != null || (player != null && player.HasMedia));
            double initialSeekHint = keepPlayback ? CurrentTime : 0.0;
            CancelPendingLoad();
            DeleteAllPendingTempFiles();
            if (!keepPlayback)
            {
                StopAllPlaybackAndCleanup();
                State = BilibiliPlaybackState.Resolving;
            }

            ErrorMessage = null;
            NoticeMessage = null;
            IsSwitchingQuality = keepPlayback;
            ResetDownloadProgress();

            long generation = Interlocked.Increment(ref loadGeneration);
            CancellationTokenSource cts = new CancellationTokenSource();
            loadCts = cts;
            CancellationToken token = cts.Token;
            BilibiliVideoPage targetPage = video.Pages[CurrentPageIndex];
            string ytDlpPath = BilibiliUplinkMod.Settings?.YtDlpPath;

            Task.Run(async () =>
            {
                try
                {
                    if (video.SourceKind == MediaSourceKind.YouTube)
                    {
                        await FetchAndDownloadYouTubeAsync(video.YouTubeVideoId, ytDlpPath, qn, keepCurrentPlayback: keepPlayback, generation, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await FetchAndStartBilibiliPageAsync(video, targetPage, qn, keepCurrentPlayback: keepPlayback, generation, token, initialSeekHint).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception error)
                {
                    EnqueueError(generation, error, keepCurrentPlayback: keepPlayback);
                }
            }, token);
        }

        public void CancelLoading()
        {
            if (!IsLoading)
            {
                return;
            }

            Interlocked.Increment(ref loadGeneration);
            CancelPendingLoad();
            DeleteAllPendingTempFiles();
            ResetDownloadProgress();

            if (IsSwitchingQuality && (dashSession != null || (player != null && player.HasMedia)))
            {
                IsSwitchingQuality = false;
                return;
            }

            IsSwitchingQuality = false;
            StopAllPlaybackAndCleanup();
            State = BilibiliPlaybackState.Idle;
            ErrorMessage = null;
            NoticeMessage = null;
        }

        public void TogglePlayPause()
        {
            if (State == BilibiliPlaybackState.Playing)
            {
                Pause();
            }
            else if (State == BilibiliPlaybackState.Paused)
            {
                Play();
            }
            else if (State == BilibiliPlaybackState.Buffering)
            {
                bufferingResumePaused = !bufferingResumePaused;
            }
        }

        public void Play()
        {
            if (State == BilibiliPlaybackState.Buffering)
            {
                bufferingResumePaused = false;
                return;
            }

            if (player == null || !player.HasMedia)
            {
                return;
            }

            player.Play(Time.realtimeSinceStartupAsDouble);
            State = player.IsPrepared ? BilibiliPlaybackState.Playing : BilibiliPlaybackState.Preparing;
        }

        public void Pause()
        {
            if (State == BilibiliPlaybackState.Buffering)
            {
                bufferingResumePaused = true;
                return;
            }

            if (player == null || !player.HasMedia)
            {
                return;
            }

            player.Pause();
            State = BilibiliPlaybackState.Paused;
        }

        public void Seek(double seconds)
        {
            double max = Duration > 0.0 ? Duration : seconds;
            double clamped = Math.Max(0.0, Math.Min(max, seconds));

            if (dashSession != null)
            {
                SeekDash(clamped);
                return;
            }

            if (player == null || !player.HasMedia)
            {
                return;
            }

            pendingSeekBaseTime = player.IsPrepared ? player.Time : 0.0;
            pendingSeekTarget = clamped;
            pendingSeekIssuedRealtime = Time.realtimeSinceStartupAsDouble;
            pendingSeekAwaitingFrame = true;
            player.Seek(clamped);
        }

        public void SeekRelative(double deltaSeconds)
        {
            if (!HasActiveMedia)
            {
                return;
            }

            Seek(CurrentTime + deltaSeconds);
        }

        public void SetPlaybackSpeed(float speed)
        {
            PlaybackSpeed = Mathf.Clamp(speed, 0.5f, 2f);
            if (player != null)
            {
                player.PlaybackSpeed = PlaybackSpeed;
            }

            if (prewarmedPlayer != null)
            {
                prewarmedPlayer.PlaybackSpeed = PlaybackSpeed;
            }

            if (BilibiliUplinkMod.Settings != null)
            {
                BilibiliUplinkMod.Settings.PlaybackSpeed = PlaybackSpeed;
                BilibiliUplinkMod.SaveSettings();
            }
        }

        public void SetVolume(float volume, bool persist = false)
        {
            float clamped = Mathf.Clamp01(volume);
            Volume = clamped <= 0.001f ? 0f : clamped;
            if (Volume > 0f && IsMuted)
            {
                IsMuted = false;
            }

            ApplyAudioToPlayer();

            if (persist && BilibiliUplinkMod.Settings != null)
            {
                BilibiliUplinkMod.Settings.Volume = Volume;
                BilibiliUplinkMod.SaveSettings();
            }
        }

        public void ToggleMute()
        {
            IsMuted = !IsMuted;
            ApplyAudioToPlayer();
        }

        public void StopAndClear()
        {
            Interlocked.Increment(ref loadGeneration);
            CancelPendingLoad();
            DrainQueue();
            DeleteAllPendingTempFiles();
            StopAllPlaybackAndCleanup();
            CurrentVideo = null;
            currentYouTubeVideo = null;
            CurrentPageIndex = 0;
            CurrentQuality = 0;
            AvailableQualities = Array.Empty<BilibiliQualityOption>();
            ErrorMessage = null;
            NoticeMessage = null;
            IsSwitchingQuality = false;
            ResetDownloadProgress();
            State = BilibiliPlaybackState.Idle;
        }

        internal void Update()
        {
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || (boundGame != null && Current.Game != boundGame))
            {
                if (State != BilibiliPlaybackState.Idle || player != null || dashSession != null)
                {
                    StopAndClear();
                }

                FrameTick?.Invoke();
                return;
            }

            FlushMainThreadQueue();

            double now = Time.realtimeSinceStartupAsDouble;

            if (dashSession != null)
            {
                TickDashStreaming(now);
            }

            if (player != null && player.HasMedia)
            {
                ApplyAudioToPlayer();
                player.PlaybackSpeed = PlaybackSpeed;
                player.Update(now);
                TryReleasePendingSeek();
            }

            // 处理本次 Update 内部事件（如 LoopPointReached / ErrorReceived）延后排入的回调，避免重入 Dispose。
            FlushMainThreadQueue();
            FrameTick?.Invoke();
        }

        private void TickDashStreaming(double now)
        {
            // 1. 若处于“缓冲中”状态：轮询目标切片是否已就绪；就绪即刻续播。
            if (State == BilibiliPlaybackState.Buffering && bufferingTargetSlice >= 0)
            {
                string fatal = dashSession.FatalError;
                if (!string.IsNullOrEmpty(fatal))
                {
                    StopAllPlaybackAndCleanup();
                    ErrorMessage = fatal;
                    State = BilibiliPlaybackState.Error;
                    Log.Warning("[Nivarian Bilibili Uplink] DASH 分片缓冲失败：" + fatal);
                    return;
                }

                if (dashSession.TryGetReadySlice(bufferingTargetSlice, out DashReadySlice ready))
                {
                    double localSeek = bufferingResumeTime.HasValue
                        ? Math.Max(0.0, bufferingResumeTime.Value - ready.StartSeconds)
                        : 0.0;
                    bool startPaused = bufferingResumePaused;
                    bufferingTargetSlice = -1;
                    bufferingResumeTime = null;
                    bufferingResumePaused = false;
                    StartDashSlicePlayback(ready, localSeek, startPaused);
                }

                return;
            }

            // 2. 预热下一片：当 activeSliceIndex + 1 已下载混流完成时，在后台静默 Prepare（TargetProvider 返回空跳过 Blit），
            //    确保当前片播放到终点时零黑屏无缝接力。
            if (activeSliceIndex >= 0)
            {
                int nextIdx = activeSliceIndex + 1;
                if (nextIdx < dashSession.SliceCount && prewarmedSliceIndex != nextIdx)
                {
                    if (dashSession.TryGetReadySlice(nextIdx, out DashReadySlice nextSlice))
                    {
                        BeginPrewarmSlice(nextSlice);
                    }
                }

                if (prewarmedPlayer != null && prewarmedPlayer.HasMedia && !prewarmedPlayer.IsPrepared)
                {
                    prewarmedPlayer.AudioMuted = true;
                    prewarmedPlayer.AudioVolume = 0f;
                    prewarmedPlayer.Update(now);
                }
            }
        }

        private void SeekDash(double targetSeconds)
        {
            DashStreamSession session = dashSession;
            if (session == null)
            {
                return;
            }

            int targetSlice = session.FindSliceIndexAtTime(targetSeconds);
            bool inActiveSlice = State != BilibiliPlaybackState.Buffering
                && targetSlice == activeSliceIndex
                && player != null
                && player.HasMedia;

            if (inActiveSlice)
            {
                double localTarget = Math.Max(0.0, targetSeconds - activeSliceStartSec);
                pendingSeekBaseTime = CurrentTime;
                pendingSeekTarget = targetSeconds;
                pendingSeekIssuedRealtime = Time.realtimeSinceStartupAsDouble;
                pendingSeekAwaitingFrame = true;
                player.Seek(localTarget);
                return;
            }

            // 跨分片 Seek：先抢占优先下载目标分片，已就绪则立刻切换，未就绪则保留末帧进入缓冲中。
            bool preservePaused = State == BilibiliPlaybackState.Paused
                || (State == BilibiliPlaybackState.Buffering && bufferingResumePaused);

            session.RequestPrioritySlice(targetSlice);
            DisposePrewarmedPlayer();

            if (session.TryGetReadySlice(targetSlice, out DashReadySlice ready))
            {
                double localSeek = Math.Max(0.0, targetSeconds - ready.StartSeconds);
                bufferingTargetSlice = -1;
                bufferingResumeTime = null;
                bufferingResumePaused = false;
                StartDashSlicePlayback(ready, localSeek, preservePaused);
            }
            else
            {
                DisposeActivePlayerOnly(releaseRenderTexture: false);
                bufferingTargetSlice = targetSlice;
                bufferingResumeTime = targetSeconds;
                bufferingResumePaused = preservePaused;
                State = BilibiliPlaybackState.Buffering;
            }
        }

        private void BeginPrewarmSlice(DashReadySlice nextSlice)
        {
            DisposePrewarmedPlayer();
            if (dashSession == null)
            {
                return;
            }

            dashSession.PinSlice(nextSlice.SliceIndex);
            prewarmedSliceIndex = nextSlice.SliceIndex;

            VideoPlayer candidate = new VideoPlayer
            {
                Looping = false,
                SkipOnDrop = true,
                AudioEnabled = true,
                AudioMuted = true,
                AudioVolume = 0f,
                PlaybackSpeed = PlaybackSpeed,
                // 预热期间返回空 VideoTarget，让解码器完成首帧解码与音频初始化但绝不覆写当前正在播放的 RenderTexture。
                TargetProvider = () => default
            };

            candidate.Prepared += () =>
            {
                if (player != candidate) return;
                if (State == BilibiliPlaybackState.Preparing)
                {
                    State = candidate.IsPaused ? BilibiliPlaybackState.Paused : BilibiliPlaybackState.Playing;
                }
            };

            AttachActivePlayerHandlers(candidate, nextSlice.SliceIndex, nextSlice.StartSeconds);
            candidate.ErrorReceived += _ =>
            {
                EnqueueMainThread(() =>
                {
                    if (prewarmedPlayer == candidate)
                    {
                        DisposePrewarmedPlayer();
                    }
                });
            };

            prewarmedPlayer = candidate;
            candidate.Media = new VideoMedia
            {
                Path = nextSlice.Mp4Path,
                Label = CurrentVideo?.Title ?? "Bilibili"
            };
            candidate.Prepare();
        }

        private void StartDashSlicePlayback(DashReadySlice slice, double localSeekSeconds, bool startPaused)
        {
            DisposeActivePlayerOnly(releaseRenderTexture: false);
            ErrorMessage = null;

            if (dashSession == null)
            {
                return;
            }

            dashSession.PinSlice(slice.SliceIndex);
            dashSession.NotifyPlaybackSlice(slice.SliceIndex);
            activeSliceIndex = slice.SliceIndex;
            activeSliceStartSec = slice.StartSeconds;

            VideoPlayer newPlayer = new VideoPlayer
            {
                Looping = false,
                SkipOnDrop = true,
                AudioEnabled = true,
                PlaybackSpeed = PlaybackSpeed,
                TargetProvider = ResolveVideoTarget
            };

            bool applyInitialSeek = localSeekSeconds > 0.15;
            if (applyInitialSeek)
            {
                pendingSeekBaseTime = slice.StartSeconds;
                pendingSeekTarget = slice.StartSeconds + localSeekSeconds;
                pendingSeekIssuedRealtime = Time.realtimeSinceStartupAsDouble;
                pendingSeekAwaitingFrame = true;
            }

            newPlayer.Prepared += () =>
            {
                if (player != newPlayer) return;
                if (applyInitialSeek && newPlayer.Length > 0.3)
                {
                    double clampedLocal = Math.Min(localSeekSeconds, Math.Max(0.0, newPlayer.Length - 0.15));
                    pendingSeekTarget = slice.StartSeconds + clampedLocal;
                    pendingSeekIssuedRealtime = Time.realtimeSinceStartupAsDouble;
                    pendingSeekAwaitingFrame = true;
                    newPlayer.Seek(clampedLocal);
                }
                else if (applyInitialSeek)
                {
                    pendingSeekTarget = null;
                    pendingSeekAwaitingFrame = false;
                }

                if (startPaused)
                {
                    newPlayer.Pause();
                    State = BilibiliPlaybackState.Paused;
                }
                else if (State == BilibiliPlaybackState.Preparing || State == BilibiliPlaybackState.Buffering)
                {
                    State = newPlayer.IsPaused ? BilibiliPlaybackState.Paused : BilibiliPlaybackState.Playing;
                }
            };

            AttachActivePlayerHandlers(newPlayer, slice.SliceIndex, slice.StartSeconds);

            player = newPlayer;
            ApplyAudioToPlayer();
            player.Media = new VideoMedia
            {
                Path = slice.Mp4Path,
                Label = CurrentVideo?.Title ?? "Bilibili"
            };
            State = BilibiliPlaybackState.Preparing;
            player.Play(Time.realtimeSinceStartupAsDouble);
        }

        private void AttachActivePlayerHandlers(VideoPlayer targetPlayer, int sliceIndex, double sliceStartSec)
        {
            targetPlayer.FrameReady += _ =>
            {
                if (player != targetPlayer) return;
                pendingSeekAwaitingFrame = false;
                TryReleasePendingSeek();
            };

            targetPlayer.LoopPointReached += () =>
            {
                EnqueueMainThread(() =>
                {
                    if (player != targetPlayer) return;
                    OnDashSliceEnded(sliceIndex);
                });
            };

            targetPlayer.ErrorReceived += message =>
            {
                EnqueueMainThread(() =>
                {
                    if (player != targetPlayer) return;
                    StopAllPlaybackAndCleanup();
                    ErrorMessage = message;
                    State = BilibiliPlaybackState.Error;
                    Log.Warning("[Nivarian Bilibili Uplink] DASH 切片解码失败：" + message);
                });
            };
        }

        private void OnDashSliceEnded(int finishedSliceIndex)
        {
            DashStreamSession session = dashSession;
            if (session == null)
            {
                StopAndClear();
                PlaybackEnded?.Invoke();
                return;
            }

            int nextIdx = finishedSliceIndex + 1;
            if (nextIdx >= session.SliceCount)
            {
                StopAndClear();
                PlaybackEnded?.Invoke();
                return;
            }

            // 1. 优先零延迟接力已预热好的下一片 VideoPlayer
            if (prewarmedPlayer != null && prewarmedSliceIndex == nextIdx && session.TryGetReadySlice(nextIdx, out DashReadySlice prewarmedSlice))
            {
                VideoPlayer promoted = prewarmedPlayer;
                prewarmedPlayer = null;
                prewarmedSliceIndex = -1;

                DisposeActivePlayerOnly(releaseRenderTexture: false);
                player = promoted;
                activeSliceIndex = nextIdx;
                activeSliceStartSec = prewarmedSlice.StartSeconds;
                session.NotifyPlaybackSlice(nextIdx);

                promoted.TargetProvider = ResolveVideoTarget;
                promoted.PlaybackSpeed = PlaybackSpeed;
                ApplyAudioToPlayer();
                promoted.Play(Time.realtimeSinceStartupAsDouble);
                State = promoted.IsPrepared ? BilibiliPlaybackState.Playing : BilibiliPlaybackState.Preparing;
                return;
            }

            // 2. 下一片已就绪但尚未预热：直接启动
            if (session.TryGetReadySlice(nextIdx, out DashReadySlice readyNext))
            {
                DisposePrewarmedPlayer();
                StartDashSlicePlayback(readyNext, 0.0, startPaused: false);
                return;
            }

            // 3. 播放追上缓存尽头：冻结末帧，显示“缓冲中”，抢占拉取下一片
            DisposePrewarmedPlayer();
            DisposeActivePlayerOnly(releaseRenderTexture: false);
            DashSlicePlan nextPlan = session.GetSlicePlan(nextIdx);
            bufferingTargetSlice = nextIdx;
            bufferingResumeTime = nextPlan != null ? nextPlan.StartSeconds : activeSliceStartSec;
            bufferingResumePaused = false;
            State = BilibiliPlaybackState.Buffering;
            session.RequestPrioritySlice(nextIdx);
        }

        private void FlushMainThreadQueue()
        {
            while (mainThreadQueue.TryDequeue(out Action action))
            {
                try
                {
                    action();
                }
                catch (Exception error)
                {
                    Log.Error("[Nivarian Bilibili Uplink] 播放队列回调异常：" + error);
                }
            }
        }

        private async Task FetchAndStartBilibiliPageAsync(
            BilibiliVideoInfo video,
            BilibiliVideoPage page,
            int requestedQuality,
            bool keepCurrentPlayback,
            long generation,
            CancellationToken token,
            double initialSeekHint = 0.0)
        {
            BilibiliStreamInfo stream = await client.FetchMp4StreamAsync(video, page, requestedQuality, token, preferDash: true).ConfigureAwait(false);

            if (stream.IsDash)
            {
                try
                {
                    await StartDashSessionAsync(stream, keepCurrentPlayback, initialSeekHint, generation, token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception dashError)
                {
                    // 仅当 DASH 初始化/首片拉取失败时自动回退 durl 整片下载，不中断用户观看。
                    Log.Warning("[Nivarian Bilibili Uplink] DASH 流初始化失败，自动回退 durl：" + dashError.GetBaseException().Message);
                    BilibiliStreamInfo fallbackStream = await client.FetchMp4StreamAsync(video, page, requestedQuality, token, preferDash: false).ConfigureAwait(false);
                    if (!fallbackStream.IsDash)
                    {
                        await DownloadAndPlayFullStreamAsync(fallbackStream, keepCurrentPlayback, generation, token).ConfigureAwait(false);
                        return;
                    }

                    throw;
                }
            }

            await DownloadAndPlayFullStreamAsync(stream, keepCurrentPlayback, generation, token).ConfigureAwait(false);
        }

        private async Task StartDashSessionAsync(
            BilibiliStreamInfo stream,
            bool keepCurrentPlayback,
            double targetStartSec,
            long generation,
            CancellationToken token)
        {
            DashStreamSession newSession = new DashStreamSession(client, stream.Dash);
            try
            {
                EnqueueMainThread(() =>
                {
                    if (generation != Interlocked.Read(ref loadGeneration)) return;
                    AvailableQualities = stream.AvailableQualities ?? Array.Empty<BilibiliQualityOption>();
                    if (!keepCurrentPlayback)
                    {
                        CurrentQuality = stream.Quality;
                        IsDashInitialBuffering = true;
                        State = BilibiliPlaybackState.Downloading;
                    }
                });

                await newSession.InitializeAsync(token).ConfigureAwait(false);
                int startSlice = newSession.FindSliceIndexAtTime(targetStartSec);
                newSession.StartBackgroundWorker(startSlice);

                // 只需等待首片（约 6 秒）就绪即可立即开播，其余分片在后台边看边缓存！
                DashReadySlice firstSlice;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != Interlocked.Read(ref loadGeneration))
                    {
                        newSession.Dispose();
                        return;
                    }

                    downloadProgress = newSession.ActiveDownloadProgress;
                    if (newSession.TryGetReadySlice(startSlice, out firstSlice))
                    {
                        break;
                    }

                    string fatal = newSession.FatalError;
                    if (!string.IsNullOrEmpty(fatal))
                    {
                        throw new InvalidOperationException(fatal);
                    }

                    await Task.Delay(50, token).ConfigureAwait(false);
                }

                EnqueueMainThread(() =>
                {
                    if (generation != Interlocked.Read(ref loadGeneration))
                    {
                        newSession.Dispose();
                        return;
                    }

                    double resumeSec = keepCurrentPlayback ? CurrentTime : 0.0;
                    bool preservePaused = keepCurrentPlayback && (IsPaused || (IsBuffering && bufferingResumePaused));
                    int finalSliceIdx = newSession.FindSliceIndexAtTime(resumeSec);

                    // 切换清晰度时保留当前 RenderTexture 末帧直至新清晰度首帧覆写，避免黑屏闪烁。
                    StopAllPlaybackAndCleanup(releaseRenderTexture: !keepCurrentPlayback);
                    dashSession = newSession;
                    CurrentQuality = stream.Quality;
                    IsSwitchingQuality = false;
                    IsDashInitialBuffering = false;
                    NoticeMessage = stream.IsPreview ? "NBU_BangumiPreviewNotice".Translate().ToString() : null;

                    if (newSession.TryGetReadySlice(finalSliceIdx, out DashReadySlice readySlice))
                    {
                        double localSeek = Math.Max(0.0, resumeSec - readySlice.StartSeconds);
                        StartDashSlicePlayback(readySlice, localSeek, preservePaused);
                    }
                    else
                    {
                        // 切换清晰度期间播放进度跨入了下一片：先进入缓冲并优先拉取该片
                        newSession.RequestPrioritySlice(finalSliceIdx);
                        bufferingTargetSlice = finalSliceIdx;
                        bufferingResumeTime = resumeSec;
                        bufferingResumePaused = preservePaused;
                        State = BilibiliPlaybackState.Buffering;
                    }
                });
            }
            catch
            {
                newSession.Dispose();
                throw;
            }
        }

        private async Task DownloadAndPlayFullStreamAsync(
            BilibiliStreamInfo stream,
            bool keepCurrentPlayback,
            long generation,
            CancellationToken token)
        {
            EnqueueMainThread(() =>
            {
                if (generation != Interlocked.Read(ref loadGeneration)) return;
                AvailableQualities = stream.AvailableQualities ?? Array.Empty<BilibiliQualityOption>();
                if (!keepCurrentPlayback)
                {
                    CurrentQuality = stream.Quality;
                    IsDashInitialBuffering = false;
                    State = BilibiliPlaybackState.Downloading;
                }
            });

            string mp4Path = await client.DownloadToTempMp4Async(
                stream,
                (progress, read, total) =>
                {
                    if (generation != Interlocked.Read(ref loadGeneration)) return;
                    downloadProgress = progress;
                    Interlocked.Exchange(ref downloadedBytes, read);
                    Interlocked.Exchange(ref totalBytes, total);
                },
                token).ConfigureAwait(false);

            TrackPendingTempFile(mp4Path);

            EnqueueMainThread(() =>
            {
                if (generation != Interlocked.Read(ref loadGeneration))
                {
                    UntrackAndDeletePendingTempFile(mp4Path);
                    return;
                }

                double resumeTime = keepCurrentPlayback ? CurrentTime : 0.0;
                bool preservePaused = keepCurrentPlayback && IsPaused;
                CurrentQuality = stream.Quality;
                IsSwitchingQuality = false;
                NoticeMessage = stream.IsPreview ? "NBU_BangumiPreviewNotice".Translate().ToString() : null;
                UntrackPendingTempFile(mp4Path);
                StartLocalFullPlayback(mp4Path, resumeTime, preservePaused);
            });
        }

        private async Task FetchAndDownloadYouTubeAsync(
            string videoId,
            string ytDlpPath,
            int requestedQuality,
            bool keepCurrentPlayback,
            long generation,
            CancellationToken token)
        {
            YouTubeResolvedVideo resolved = currentYouTubeVideo;
            bool usedCache = resolved != null
                && !resolved.IsExpired
                && string.Equals(resolved.Info.YouTubeVideoId, videoId, StringComparison.Ordinal);
            if (!usedCache)
            {
                resolved = await youTubeClient.ResolveVideoAsync(videoId, ytDlpPath, token).ConfigureAwait(false);
            }

            BilibiliStreamInfo stream = resolved.BuildStreamInfo(requestedQuality);
            EnqueueMainThread(() =>
            {
                if (generation != Interlocked.Read(ref loadGeneration)) return;
                currentYouTubeVideo = resolved;
                CurrentVideo = resolved.Info;
                CurrentPageIndex = 0;
                AvailableQualities = stream.AvailableQualities ?? Array.Empty<BilibiliQualityOption>();
                if (!keepCurrentPlayback)
                {
                    CurrentQuality = stream.Quality;
                    IsDashInitialBuffering = false;
                    State = BilibiliPlaybackState.Downloading;
                }
            });

            string mp4Path;
            try
            {
                mp4Path = await DownloadYouTubeWithProgressAsync(stream, generation, token).ConfigureAwait(false);
            }
            catch (Exception) when (usedCache && !token.IsCancellationRequested)
            {
                resolved = await youTubeClient.ResolveVideoAsync(videoId, ytDlpPath, token).ConfigureAwait(false);
                stream = resolved.BuildStreamInfo(requestedQuality);
                EnqueueMainThread(() =>
                {
                    if (generation != Interlocked.Read(ref loadGeneration)) return;
                    currentYouTubeVideo = resolved;
                    AvailableQualities = stream.AvailableQualities ?? Array.Empty<BilibiliQualityOption>();
                });
                mp4Path = await DownloadYouTubeWithProgressAsync(stream, generation, token).ConfigureAwait(false);
            }

            TrackPendingTempFile(mp4Path);

            EnqueueMainThread(() =>
            {
                if (generation != Interlocked.Read(ref loadGeneration))
                {
                    UntrackAndDeletePendingTempFile(mp4Path);
                    return;
                }

                double resumeTime = keepCurrentPlayback ? CurrentTime : 0.0;
                bool preservePaused = keepCurrentPlayback && IsPaused;
                CurrentQuality = stream.Quality;
                IsSwitchingQuality = false;
                NoticeMessage = null;
                UntrackPendingTempFile(mp4Path);
                StartLocalFullPlayback(mp4Path, resumeTime, preservePaused);
            });
        }

        private Task<string> DownloadYouTubeWithProgressAsync(BilibiliStreamInfo stream, long generation, CancellationToken token)
        {
            return youTubeClient.DownloadToTempMp4Async(
                stream,
                (progress, read, total) =>
                {
                    if (generation != Interlocked.Read(ref loadGeneration)) return;
                    downloadProgress = progress;
                    Interlocked.Exchange(ref downloadedBytes, read);
                    Interlocked.Exchange(ref totalBytes, total);
                },
                token);
        }

        private void StartLocalFullPlayback(string mp4Path, double resumeSeekSeconds, bool startPaused)
        {
            StopAllPlaybackAndCleanup();
            currentTempFile = mp4Path;
            ErrorMessage = null;

            VideoPlayer newPlayer = new VideoPlayer
            {
                Looping = false,
                SkipOnDrop = true,
                AudioEnabled = true,
                PlaybackSpeed = PlaybackSpeed,
                TargetProvider = ResolveVideoTarget
            };

            newPlayer.Prepared += () =>
            {
                if (player != newPlayer) return;
                if (resumeSeekSeconds > 0.5 && newPlayer.Length > 1.0)
                {
                    newPlayer.Seek(Math.Min(resumeSeekSeconds, Math.Max(0.0, newPlayer.Length - 0.5)));
                }

                if (startPaused)
                {
                    newPlayer.Pause();
                    State = BilibiliPlaybackState.Paused;
                }
                else if (State == BilibiliPlaybackState.Preparing)
                {
                    State = newPlayer.IsPaused ? BilibiliPlaybackState.Paused : BilibiliPlaybackState.Playing;
                }
            };

            newPlayer.FrameReady += _ =>
            {
                if (player != newPlayer) return;
                pendingSeekAwaitingFrame = false;
                TryReleasePendingSeek();
            };

            newPlayer.LoopPointReached += () =>
            {
                EnqueueMainThread(() =>
                {
                    if (player != newPlayer) return;
                    StopAndClear();
                    PlaybackEnded?.Invoke();
                });
            };

            newPlayer.ErrorReceived += message =>
            {
                EnqueueMainThread(() =>
                {
                    if (player != newPlayer) return;
                    StopAllPlaybackAndCleanup();
                    ErrorMessage = message;
                    State = BilibiliPlaybackState.Error;
                    Log.Warning("[Nivarian Bilibili Uplink] 视频解码失败：" + message);
                });
            };

            player = newPlayer;
            ApplyAudioToPlayer();
            player.Media = new VideoMedia
            {
                Path = mp4Path,
                Label = CurrentVideo?.Title ?? "Bilibili"
            };
            State = BilibiliPlaybackState.Preparing;
            player.Play(Time.realtimeSinceStartupAsDouble);
        }

        private VideoTarget ResolveVideoTarget()
        {
            if (player == null)
            {
                return default;
            }

            int width = Math.Max(16, player.Width);
            int height = Math.Max(16, player.Height);
            if (renderTexture != null && (renderTexture.width != width || renderTexture.height != height))
            {
                renderTexture.Release();
                renderTexture = null;
            }

            if (renderTexture == null)
            {
                renderTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
                {
                    name = "NBU_VideoTarget"
                };
                renderTexture.Create();
            }

            return new VideoTarget(renderTexture.GpuTexture, renderTexture.width, renderTexture.height, VideoAspect.Stretch);
        }

        private void ApplyAudioToPlayer()
        {
            if (player == null)
            {
                return;
            }

            float effectiveVolume = Mathf.Clamp01(Volume * Prefs.VolumeMaster);
            bool effectiveMute = IsMuted || effectiveVolume <= 0.001f;
            player.AudioVolume = effectiveMute ? 0f : effectiveVolume;
            player.AudioMuted = effectiveMute;
        }

        private void TryReleasePendingSeek()
        {
            if (!pendingSeekTarget.HasValue || player == null || !player.IsPrepared)
            {
                return;
            }

            bool timedOut = Time.realtimeSinceStartupAsDouble - pendingSeekIssuedRealtime >= 1.8;
            if (pendingSeekAwaitingFrame && !timedOut)
            {
                return;
            }

            double target = pendingSeekTarget.Value;
            double actual = (dashSession != null ? activeSliceStartSec : 0.0) + player.Time;
            bool reachedTarget = Math.Abs(actual - target) <= 1.5;
            bool jumpedDirection = Math.Abs(target - pendingSeekBaseTime) > 1.0
                && Math.Abs(actual - pendingSeekBaseTime) > 0.8
                && (actual > pendingSeekBaseTime) == (target > pendingSeekBaseTime);

            if (reachedTarget || jumpedDirection || timedOut)
            {
                pendingSeekTarget = null;
                pendingSeekAwaitingFrame = false;
            }
        }

        private void DisposeActivePlayerOnly(bool releaseRenderTexture)
        {
            pendingSeekTarget = null;
            pendingSeekAwaitingFrame = false;

            if (player != null)
            {
                try
                {
                    player.Dispose();
                }
                catch (Exception error)
                {
                    Log.Warning("[Nivarian Bilibili Uplink] 释放 VideoPlayer 异常：" + error.Message);
                }

                player = null;
            }

            if (dashSession != null && activeSliceIndex >= 0)
            {
                dashSession.UnpinSlice(activeSliceIndex);
            }

            activeSliceIndex = -1;

            if (releaseRenderTexture && renderTexture != null)
            {
                try
                {
                    renderTexture.Release();
                }
                catch
                {
                }

                renderTexture = null;
            }
        }

        private void DisposePrewarmedPlayer()
        {
            if (prewarmedPlayer != null)
            {
                try
                {
                    prewarmedPlayer.Dispose();
                }
                catch
                {
                }

                prewarmedPlayer = null;
            }

            if (dashSession != null && prewarmedSliceIndex >= 0)
            {
                dashSession.UnpinSlice(prewarmedSliceIndex);
            }

            prewarmedSliceIndex = -1;
        }

        private void StopAllPlaybackAndCleanup(bool releaseRenderTexture = true)
        {
            DisposePrewarmedPlayer();
            DisposeActivePlayerOnly(releaseRenderTexture: releaseRenderTexture);

            bufferingTargetSlice = -1;
            bufferingResumeTime = null;
            bufferingResumePaused = false;
            activeSliceStartSec = 0.0;
            IsDashInitialBuffering = false;

            if (dashSession != null)
            {
                try
                {
                    dashSession.Dispose();
                }
                catch
                {
                }

                dashSession = null;
            }

            if (!string.IsNullOrEmpty(currentTempFile))
            {
                string toDelete = currentTempFile;
                currentTempFile = null;
                BilibiliTempCache.DeleteFileSafe(toDelete);
            }
        }

        private void CancelPendingLoad()
        {
            if (loadCts != null)
            {
                try
                {
                    loadCts.Cancel();
                    loadCts.Dispose();
                }
                catch
                {
                }

                loadCts = null;
            }
        }

        private void ResetDownloadProgress()
        {
            downloadProgress = 0f;
            Interlocked.Exchange(ref downloadedBytes, 0L);
            Interlocked.Exchange(ref totalBytes, -1L);
        }

        private void EnqueueError(long generation, Exception error, bool keepCurrentPlayback)
        {
            string message = error.GetBaseException().Message;
            EnqueueMainThread(() =>
            {
                if (generation != Interlocked.Read(ref loadGeneration)) return;
                if (keepCurrentPlayback && (dashSession != null || (player != null && player.HasMedia)))
                {
                    IsSwitchingQuality = false;
                    NoticeMessage = "NBU_SwitchQualityFailed".Translate(message).ToString();
                    Log.Warning("[Nivarian Bilibili Uplink] 切换清晰度失败，保留当前播放：" + message);
                    return;
                }

                IsSwitchingQuality = false;
                StopAllPlaybackAndCleanup();
                ErrorMessage = message;
                State = BilibiliPlaybackState.Error;
                Log.Warning("[Nivarian Bilibili Uplink] 视频加载失败：" + message);
            });
        }

        private void TrackPendingTempFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (pendingFilesLock)
            {
                pendingTempFiles.Add(path);
            }
        }

        private void UntrackPendingTempFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (pendingFilesLock)
            {
                pendingTempFiles.Remove(path);
            }
        }

        private void UntrackAndDeletePendingTempFile(string path)
        {
            UntrackPendingTempFile(path);
            BilibiliTempCache.DeleteFileSafe(path);
        }

        private void DeleteAllPendingTempFiles()
        {
            string[] snapshot;
            lock (pendingFilesLock)
            {
                if (pendingTempFiles.Count == 0) return;
                snapshot = new string[pendingTempFiles.Count];
                pendingTempFiles.CopyTo(snapshot);
                pendingTempFiles.Clear();
            }

            foreach (string path in snapshot)
            {
                BilibiliTempCache.DeleteFileSafe(path);
            }
        }

        private void EnqueueMainThread(Action action)
        {
            mainThreadQueue.Enqueue(action);
        }

        private void DrainQueue()
        {
            while (mainThreadQueue.TryDequeue(out _))
            {
            }
        }

        private void OnActiveSceneChanged(Scene previous, Scene next)
        {
            if (!string.Equals(next.name, "Play", StringComparison.OrdinalIgnoreCase))
            {
                StopAndClear();
            }
        }

        private void OnSceneUnloaded(Scene scene)
        {
            if (string.Equals(scene.name, "Play", StringComparison.OrdinalIgnoreCase))
            {
                StopAndClear();
            }
        }

        private static int FindPageIndex(BilibiliVideoInfo info, BilibiliVideoRef videoRef)
        {
            if (videoRef.SourceKind == MediaSourceKind.BilibiliBangumi && videoRef.EpId.HasValue)
            {
                for (int i = 0; i < info.Pages.Count; i++)
                {
                    if (info.Pages[i].EpId == videoRef.EpId.Value)
                    {
                        return i;
                    }
                }
            }

            for (int i = 0; i < info.Pages.Count; i++)
            {
                if (info.Pages[i].Page == videoRef.Page)
                {
                    return i;
                }
            }

            return 0;
        }
    }
}
