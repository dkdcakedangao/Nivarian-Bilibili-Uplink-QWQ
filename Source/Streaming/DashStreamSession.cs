using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NivarianBilibiliUplink
{
    internal sealed class DashReadySlice
    {
        public int SliceIndex { get; }
        public string Mp4Path { get; }
        public double StartSeconds { get; }
        public double DurationSeconds { get; }

        public double EndSeconds => StartSeconds + DurationSeconds;

        public DashReadySlice(int sliceIndex, string mp4Path, double startSeconds, double durationSeconds)
        {
            SliceIndex = sliceIndex;
            Mp4Path = mp4Path;
            StartSeconds = startSeconds;
            DurationSeconds = durationSeconds;
        }
    }

    internal sealed class DashSlicePlan
    {
        public int SliceIndex { get; }
        public double StartSeconds { get; }
        public double DurationSeconds { get; }
        public long VideoByteStart { get; }
        public long VideoByteEnd { get; }
        public bool HasAudio { get; }
        public long AudioByteStart { get; }
        public long AudioByteEnd { get; }

        public double EndSeconds => StartSeconds + DurationSeconds;

        public DashSlicePlan(
            int sliceIndex,
            double startSeconds,
            double durationSeconds,
            long videoByteStart,
            long videoByteEnd,
            bool hasAudio,
            long audioByteStart,
            long audioByteEnd)
        {
            SliceIndex = sliceIndex;
            StartSeconds = startSeconds;
            DurationSeconds = durationSeconds;
            VideoByteStart = videoByteStart;
            VideoByteEnd = videoByteEnd;
            HasAudio = hasAudio;
            AudioByteStart = audioByteStart;
            AudioByteEnd = audioByteEnd;
        }
    }

    // DASH 分段边看边缓存会话：拉取 init+sidx 后按 ~6s 首片 + ~12s 后续片后台按需下载并零重编码混流为标准 MP4 切片，
    // 支持任意位置 Seek 抢占优先拉取、环形淘汰过期临时文件、引用计数防删占用中切片。
    internal sealed class DashStreamSession : IDisposable
    {
        private const double FirstSliceTargetSeconds = 6.0;
        private const double RegularSliceTargetSeconds = 12.0;
        private const int LookaheadSlices = 3;
        private const int RetainBehindSlices = 1;
        private const int RetainAheadSlices = 4;

        private readonly BilibiliClient client;
        private readonly DashStreamInfo dash;
        private readonly object stateLock = new object();
        private readonly Dictionary<int, DashReadySlice> readySlices = new Dictionary<int, DashReadySlice>();
        private readonly Dictionary<int, int> pinnedCounts = new Dictionary<int, int>();
        private readonly SemaphoreSlim wakeSignal = new SemaphoreSlim(0, int.MaxValue);
        private readonly CancellationTokenSource workerCts = new CancellationTokenSource();
        private CancellationTokenSource activeFetchCts;

        private Fmp4InitInfo videoInit;
        private Fmp4InitInfo audioInit;
        private List<DashSlicePlan> plans = new List<DashSlicePlan>();

        private int playbackSliceIndex;
        private int prioritySliceIndex = -1;
        private int downloadingSliceIndex = -1;
        private volatile float downloadingProgress;
        private volatile string fatalError;
        private bool workerStarted;
        private bool disposed;

        public int SliceCount => plans.Count;
        public double TotalDuration { get; private set; }
        public string FatalError => fatalError;
        public float ActiveDownloadProgress => downloadingProgress;
        public int DownloadingSliceIndex => Volatile.Read(ref downloadingSliceIndex);

        public DashStreamSession(BilibiliClient client, DashStreamInfo dash)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.dash = dash ?? throw new ArgumentNullException(nameof(dash));
        }

        public async Task InitializeAsync(CancellationToken token)
        {
            DashTrackInfo videoTrack = dash.VideoTrack;
            DashTrackInfo audioTrack = dash.AudioTrack;
            if (videoTrack == null || !videoTrack.HasValidRanges)
            {
                throw new InvalidDataException("DASH video track missing valid init/index byte ranges.");
            }

            Task<byte[]> videoInitTask = client.FetchByteRangeAsync(
                videoTrack.PrimaryUrl, videoTrack.BackupUrls,
                videoTrack.InitRangeStart, videoTrack.InitRangeEnd, null, token);
            Task<byte[]> videoSidxTask = client.FetchByteRangeAsync(
                videoTrack.PrimaryUrl, videoTrack.BackupUrls,
                videoTrack.IndexRangeStart, videoTrack.IndexRangeEnd, null, token);

            Task<byte[]> audioInitTask = null;
            Task<byte[]> audioSidxTask = null;
            if (audioTrack != null && audioTrack.HasValidRanges)
            {
                audioInitTask = client.FetchByteRangeAsync(
                    audioTrack.PrimaryUrl, audioTrack.BackupUrls,
                    audioTrack.InitRangeStart, audioTrack.InitRangeEnd, null, token);
                audioSidxTask = client.FetchByteRangeAsync(
                    audioTrack.PrimaryUrl, audioTrack.BackupUrls,
                    audioTrack.IndexRangeStart, audioTrack.IndexRangeEnd, null, token);
            }

            List<Task> tasks = new List<Task> { videoInitTask, videoSidxTask };
            if (audioInitTask != null)
            {
                tasks.Add(audioInitTask);
                tasks.Add(audioSidxTask);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            videoInit = Fmp4Remuxer.ParseInitSegment(videoInitTask.Result);
            List<SidxSegment> videoSegments = Fmp4Remuxer.ParseSidx(videoSidxTask.Result, videoTrack.IndexRangeEnd);
            if (videoSegments.Count == 0)
            {
                throw new InvalidDataException("DASH video sidx contains no playable segments.");
            }

            List<SidxSegment> audioSegments = null;
            if (audioInitTask != null && audioSidxTask != null)
            {
                try
                {
                    audioInit = Fmp4Remuxer.ParseInitSegment(audioInitTask.Result);
                    audioSegments = Fmp4Remuxer.ParseSidx(audioSidxTask.Result, audioTrack.IndexRangeEnd);
                    if (audioSegments.Count == 0)
                    {
                        audioInit = null;
                        audioSegments = null;
                    }
                }
                catch
                {
                    // 音频索引异常时降级为纯视频播放，不中断整体播放。
                    audioInit = null;
                    audioSegments = null;
                }
            }

            plans = BuildSlicePlans(videoSegments, audioSegments);
            if (plans.Count == 0)
            {
                throw new InvalidDataException("Failed to build DASH slice schedule.");
            }

            double lastEnd = plans[plans.Count - 1].EndSeconds;
            TotalDuration = Math.Max(lastEnd, dash.DurationSeconds);
        }

        public void StartBackgroundWorker(int initialSliceIndex = 0)
        {
            lock (stateLock)
            {
                if (disposed || workerStarted)
                {
                    return;
                }

                workerStarted = true;
                int clamped = ClampSliceIndex(initialSliceIndex);
                playbackSliceIndex = clamped;
                prioritySliceIndex = clamped;
            }

            SignalWorker();
            Task.Run(WorkerLoopAsync);
        }

        public DashSlicePlan GetSlicePlan(int sliceIndex)
        {
            if (sliceIndex < 0 || sliceIndex >= plans.Count)
            {
                return null;
            }

            return plans[sliceIndex];
        }

        public int FindSliceIndexAtTime(double seconds)
        {
            if (plans.Count == 0)
            {
                return 0;
            }

            if (seconds <= 0.0)
            {
                return 0;
            }

            for (int i = 0; i < plans.Count; i++)
            {
                if (seconds < plans[i].EndSeconds - 0.001)
                {
                    return i;
                }
            }

            return plans.Count - 1;
        }

        public bool TryGetReadySlice(int sliceIndex, out DashReadySlice slice)
        {
            lock (stateLock)
            {
                return readySlices.TryGetValue(sliceIndex, out slice);
            }
        }

        public double GetBufferedUntilSeconds(int fromSliceIndex)
        {
            lock (stateLock)
            {
                if (plans.Count == 0)
                {
                    return 0.0;
                }

                int idx = ClampSliceIndex(fromSliceIndex);
                double frontier = plans[idx].StartSeconds;
                while (idx < plans.Count && readySlices.TryGetValue(idx, out DashReadySlice ready))
                {
                    frontier = Math.Max(frontier, ready.EndSeconds);
                    idx++;
                }

                return Math.Min(TotalDuration, frontier);
            }
        }

        public void NotifyPlaybackSlice(int sliceIndex)
        {
            lock (stateLock)
            {
                if (disposed) return;
                playbackSliceIndex = ClampSliceIndex(sliceIndex);
            }

            EvictOutOfWindowSlices();
            SignalWorker();
        }

        public void RequestPrioritySlice(int sliceIndex)
        {
            CancellationTokenSource fetchToCancel = null;
            lock (stateLock)
            {
                if (disposed) return;
                int clamped = ClampSliceIndex(sliceIndex);
                playbackSliceIndex = clamped;
                prioritySliceIndex = clamped;
                fatalError = null;
                if (Volatile.Read(ref downloadingSliceIndex) != clamped && activeFetchCts != null)
                {
                    fetchToCancel = activeFetchCts;
                }
            }

            if (fetchToCancel != null)
            {
                try
                {
                    fetchToCancel.Cancel();
                }
                catch
                {
                }
            }

            EvictOutOfWindowSlices();
            SignalWorker();
        }

        public void PinSlice(int sliceIndex)
        {
            if (sliceIndex < 0) return;
            lock (stateLock)
            {
                pinnedCounts[sliceIndex] = pinnedCounts.TryGetValue(sliceIndex, out int count) ? count + 1 : 1;
            }
        }

        public void UnpinSlice(int sliceIndex)
        {
            if (sliceIndex < 0) return;
            lock (stateLock)
            {
                if (pinnedCounts.TryGetValue(sliceIndex, out int count))
                {
                    if (count <= 1) pinnedCounts.Remove(sliceIndex);
                    else pinnedCounts[sliceIndex] = count - 1;
                }
            }

            EvictOutOfWindowSlices();
        }

        public void Dispose()
        {
            List<string> toDelete = new List<string>();
            bool disposePrimitivesNow;
            CancellationTokenSource fetchToCancel;
            lock (stateLock)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                disposePrimitivesNow = !workerStarted;
                fetchToCancel = activeFetchCts;
                foreach (DashReadySlice slice in readySlices.Values)
                {
                    if (!string.IsNullOrEmpty(slice.Mp4Path))
                    {
                        toDelete.Add(slice.Mp4Path);
                    }
                }

                readySlices.Clear();
                pinnedCounts.Clear();
            }

            try
            {
                fetchToCancel?.Cancel();
            }
            catch
            {
            }

            try
            {
                workerCts.Cancel();
            }
            catch
            {
            }

            SignalWorker();

            foreach (string path in toDelete)
            {
                BilibiliTempCache.DeleteFileSafe(path);
            }

            // 若后台 worker 已启动，由 worker 退出时的 finally 释放 workerCts/wakeSignal，避免在途请求撞上 ObjectDisposedException。
            if (disposePrimitivesNow)
            {
                DisposeSyncPrimitivesSafe();
            }
        }

        private void DisposeSyncPrimitivesSafe()
        {
            try
            {
                workerCts.Dispose();
                wakeSignal.Dispose();
            }
            catch
            {
            }
        }

        private async Task WorkerLoopAsync()
        {
            CancellationToken sessionToken = workerCts.Token;
            try
            {
                while (!sessionToken.IsCancellationRequested)
                {
                    int targetSlice = SelectNextSliceToFetch();
                    if (targetSlice < 0)
                    {
                        try
                        {
                            await wakeSignal.WaitAsync(sessionToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }

                        continue;
                    }

                    Volatile.Write(ref downloadingSliceIndex, targetSlice);
                    downloadingProgress = 0f;

                    using (CancellationTokenSource fetchCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken))
                    {
                        lock (stateLock)
                        {
                            activeFetchCts = fetchCts;
                        }

                        try
                        {
                            DashReadySlice ready = await FetchAndMuxSliceWithRetryAsync(targetSlice, fetchCts.Token).ConfigureAwait(false);
                            bool keepFile = false;
                            lock (stateLock)
                            {
                                if (!disposed)
                                {
                                    if (!readySlices.ContainsKey(targetSlice))
                                    {
                                        readySlices[targetSlice] = ready;
                                        keepFile = true;
                                    }

                                    if (prioritySliceIndex == targetSlice)
                                    {
                                        prioritySliceIndex = -1;
                                    }
                                }
                            }

                            if (!keepFile)
                            {
                                BilibiliTempCache.DeleteFileSafe(ready.Mp4Path);
                            }

                            downloadingProgress = 1f;
                            EvictOutOfWindowSlices();
                        }
                        catch (OperationCanceledException)
                        {
                            if (sessionToken.IsCancellationRequested)
                            {
                                break;
                            }

                            // 仅被 Seek 抢占取消当前在途下载：立即进入下一轮拉取最新优先分片。
                            continue;
                        }
                        catch (Exception error)
                        {
                            if (sessionToken.IsCancellationRequested)
                            {
                                break;
                            }

                            bool isCritical;
                            lock (stateLock)
                            {
                                isCritical = targetSlice == playbackSliceIndex || targetSlice == prioritySliceIndex;
                            }

                            if (isCritical)
                            {
                                fatalError = error.GetBaseException().Message;
                                try
                                {
                                    await wakeSignal.WaitAsync(sessionToken).ConfigureAwait(false);
                                }
                                catch
                                {
                                    break;
                                }
                            }
                            else
                            {
                                try
                                {
                                    await Task.Delay(500, sessionToken).ConfigureAwait(false);
                                }
                                catch
                                {
                                    break;
                                }
                            }
                        }
                        finally
                        {
                            lock (stateLock)
                            {
                                if (activeFetchCts == fetchCts)
                                {
                                    activeFetchCts = null;
                                }
                            }

                            Volatile.Write(ref downloadingSliceIndex, -1);
                        }
                    }
                }
            }
            finally
            {
                if (disposed)
                {
                    DisposeSyncPrimitivesSafe();
                }
            }
        }

        private int SelectNextSliceToFetch()
        {
            lock (stateLock)
            {
                if (disposed || plans.Count == 0)
                {
                    return -1;
                }

                if (prioritySliceIndex >= 0 && prioritySliceIndex < plans.Count && !readySlices.ContainsKey(prioritySliceIndex))
                {
                    return prioritySliceIndex;
                }

                int start = ClampSliceIndex(playbackSliceIndex);
                int maxIdx = Math.Min(plans.Count - 1, start + LookaheadSlices);
                for (int i = start; i <= maxIdx; i++)
                {
                    if (!readySlices.ContainsKey(i))
                    {
                        return i;
                    }
                }

                return -1;
            }
        }

        private async Task<DashReadySlice> FetchAndMuxSliceWithRetryAsync(int sliceIndex, CancellationToken token)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return await FetchAndMuxSingleSliceAsync(sliceIndex, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    lastError = error;
                    if (attempt < 2)
                    {
                        await Task.Delay(350 * (attempt + 1), token).ConfigureAwait(false);
                    }
                }
            }

            throw lastError ?? new InvalidOperationException("Failed to fetch DASH slice #" + sliceIndex);
        }

        private async Task<DashReadySlice> FetchAndMuxSingleSliceAsync(int sliceIndex, CancellationToken token)
        {
            DashSlicePlan plan = plans[sliceIndex];
            DashTrackInfo videoTrack = dash.VideoTrack;
            DashTrackInfo audioTrack = dash.AudioTrack;

            long videoExpected = plan.VideoByteEnd - plan.VideoByteStart + 1L;
            long audioExpected = plan.HasAudio ? (plan.AudioByteEnd - plan.AudioByteStart + 1L) : 0L;
            long totalExpected = Math.Max(1L, videoExpected + audioExpected);
            long videoRead = 0L;
            long audioRead = 0L;

            Task<byte[]> videoTask = client.FetchByteRangeAsync(
                videoTrack.PrimaryUrl,
                videoTrack.BackupUrls,
                plan.VideoByteStart,
                plan.VideoByteEnd,
                (read, _) =>
                {
                    Interlocked.Exchange(ref videoRead, read);
                    long combined = Interlocked.Read(ref videoRead) + Interlocked.Read(ref audioRead);
                    downloadingProgress = Math.Min(0.95f, (float)combined / totalExpected);
                },
                token);

            Task<byte[]> audioTask = null;
            if (plan.HasAudio && audioTrack != null && audioInit != null)
            {
                audioTask = client.FetchByteRangeAsync(
                    audioTrack.PrimaryUrl,
                    audioTrack.BackupUrls,
                    plan.AudioByteStart,
                    plan.AudioByteEnd,
                    (read, _) =>
                    {
                        Interlocked.Exchange(ref audioRead, read);
                        long combined = Interlocked.Read(ref videoRead) + Interlocked.Read(ref audioRead);
                        downloadingProgress = Math.Min(0.95f, (float)combined / totalExpected);
                    },
                    token);
            }

            byte[] videoBytes;
            byte[] audioBytes = null;
            if (audioTask != null)
            {
                await Task.WhenAll(videoTask, audioTask).ConfigureAwait(false);
                videoBytes = videoTask.Result;
                audioBytes = audioTask.Result;
            }
            else
            {
                videoBytes = await videoTask.ConfigureAwait(false);
            }

            List<Fmp4Sample> videoSamples = Fmp4Remuxer.ParseMediaFragments(videoBytes, videoInit, plan.VideoByteStart);
            if (videoSamples.Count == 0)
            {
                throw new InvalidDataException("DASH video slice #" + sliceIndex + " produced zero samples.");
            }

            List<Fmp4Sample> audioSamples = audioBytes != null && audioInit != null
                ? Fmp4Remuxer.ParseMediaFragments(audioBytes, audioInit, plan.AudioByteStart)
                : null;

            string partPath = BilibiliTempCache.CreatePartFilePath();
            try
            {
                double actualDuration = Fmp4Remuxer.MuxSliceToFile(partPath, videoInit, videoSamples, audioInit, audioSamples);
                string mp4Path = BilibiliTempCache.PromoteToMp4(partPath);
                return new DashReadySlice(sliceIndex, mp4Path, plan.StartSeconds, actualDuration > 0.05 ? actualDuration : plan.DurationSeconds);
            }
            catch
            {
                BilibiliTempCache.DeleteFileSafe(partPath);
                throw;
            }
        }

        private void EvictOutOfWindowSlices()
        {
            List<string> filesToDelete = null;
            lock (stateLock)
            {
                if (disposed)
                {
                    return;
                }

                int minKeep = playbackSliceIndex - RetainBehindSlices;
                int maxKeep = playbackSliceIndex + RetainAheadSlices;
                List<int> staleKeys = null;

                foreach (KeyValuePair<int, DashReadySlice> kv in readySlices)
                {
                    int idx = kv.Key;
                    if (idx >= minKeep && idx <= maxKeep)
                    {
                        continue;
                    }

                    if (pinnedCounts.TryGetValue(idx, out int pins) && pins > 0)
                    {
                        continue;
                    }

                    if (staleKeys == null) staleKeys = new List<int>();
                    staleKeys.Add(idx);
                }

                if (staleKeys != null)
                {
                    filesToDelete = new List<string>(staleKeys.Count);
                    for (int i = 0; i < staleKeys.Count; i++)
                    {
                        int idx = staleKeys[i];
                        if (readySlices.TryGetValue(idx, out DashReadySlice slice))
                        {
                            readySlices.Remove(idx);
                            if (!string.IsNullOrEmpty(slice.Mp4Path))
                            {
                                filesToDelete.Add(slice.Mp4Path);
                            }
                        }
                    }
                }
            }

            if (filesToDelete != null)
            {
                for (int i = 0; i < filesToDelete.Count; i++)
                {
                    BilibiliTempCache.DeleteFileSafe(filesToDelete[i]);
                }
            }
        }

        private void SignalWorker()
        {
            try
            {
                if (!disposed)
                {
                    wakeSignal.Release();
                }
            }
            catch
            {
            }
        }

        private int ClampSliceIndex(int index)
        {
            if (plans.Count == 0) return 0;
            if (index < 0) return 0;
            if (index >= plans.Count) return plans.Count - 1;
            return index;
        }

        private static List<DashSlicePlan> BuildSlicePlans(List<SidxSegment> videoSegments, List<SidxSegment> audioSegments)
        {
            List<DashSlicePlan> result = new List<DashSlicePlan>();
            int cursor = 0;
            while (cursor < videoSegments.Count)
            {
                double targetDur = result.Count == 0 ? FirstSliceTargetSeconds : RegularSliceTargetSeconds;
                double sliceStart = videoSegments[cursor].StartSeconds;
                long vByteStart = videoSegments[cursor].ByteStart;
                long vByteEnd = videoSegments[cursor].ByteEnd;
                double accumDur = videoSegments[cursor].DurationSeconds;
                cursor++;

                while (cursor < videoSegments.Count && accumDur < targetDur)
                {
                    vByteEnd = videoSegments[cursor].ByteEnd;
                    accumDur += videoSegments[cursor].DurationSeconds;
                    cursor++;
                }

                double sliceEnd = sliceStart + accumDur;
                bool hasAudio = false;
                long aByteStart = 0;
                long aByteEnd = 0;

                if (audioSegments != null && audioSegments.Count > 0)
                {
                    for (int a = 0; a < audioSegments.Count; a++)
                    {
                        SidxSegment aseg = audioSegments[a];
                        if (aseg.EndSeconds >= sliceStart - 0.05 && aseg.StartSeconds <= sliceEnd + 0.05)
                        {
                            if (!hasAudio)
                            {
                                hasAudio = true;
                                aByteStart = aseg.ByteStart;
                                aByteEnd = aseg.ByteEnd;
                            }
                            else
                            {
                                aByteEnd = Math.Max(aByteEnd, aseg.ByteEnd);
                            }
                        }
                    }
                }

                result.Add(new DashSlicePlan(
                    result.Count,
                    sliceStart,
                    accumDur,
                    vByteStart,
                    vByteEnd,
                    hasAudio,
                    aByteStart,
                    aByteEnd));
            }

            return result;
        }
    }
}
