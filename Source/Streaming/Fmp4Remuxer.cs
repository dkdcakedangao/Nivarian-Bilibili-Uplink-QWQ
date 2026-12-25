using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NivarianBilibiliUplink
{
    internal sealed class Fmp4InitInfo
    {
        public bool IsVideo { get; set; }
        public bool IsAudio { get; set; }
        public uint TrackId { get; set; } = 1;
        public uint Timescale { get; set; }
        public uint Width { get; set; }
        public uint Height { get; set; }
        public uint DefaultSampleDuration { get; set; }
        public uint DefaultSampleSize { get; set; }
        public uint DefaultSampleFlags { get; set; }
        public byte[] StsdPayload { get; set; }
    }

    internal readonly struct SidxSegment
    {
        public readonly int Index;
        public readonly double StartSeconds;
        public readonly double DurationSeconds;
        public readonly long ByteStart;
        public readonly long ByteEnd;

        public double EndSeconds => StartSeconds + DurationSeconds;

        public SidxSegment(int index, double startSeconds, double durationSeconds, long byteStart, long byteEnd)
        {
            Index = index;
            StartSeconds = startSeconds;
            DurationSeconds = durationSeconds;
            ByteStart = byteStart;
            ByteEnd = byteEnd;
        }
    }

    internal sealed class Fmp4Sample
    {
        public long Dts;
        public int Cto;
        public uint Duration;
        public bool IsSync;
        public byte[] Data;

        public long Pts => Dts + Cto;
    }

    // 纯 C# ISO/IEC 14496-12 fMP4 解析器（init/sidx/moof+mdat）与零重编码标准 MP4 混流器。
    // 直接搬运原始编码样本（H.264/HEVC/AV1 + AAC）写入标准 ftyp+moov+mdat，供 1.7 Waylith.VideoDecode 播放。
    internal static class Fmp4Remuxer
    {
        public static Fmp4InitInfo ParseInitSegment(byte[] initBytes)
        {
            if (initBytes == null || initBytes.Length < 16)
            {
                throw new InvalidDataException("fMP4 init segment is empty.");
            }

            if (!TryFindBox(initBytes, "moov", out ReadOnlySpan<byte> moov))
            {
                throw new InvalidDataException("fMP4 init segment missing moov box.");
            }

            Fmp4InitInfo info = new Fmp4InitInfo();

            if (TryFindBox(moov, "trak", out ReadOnlySpan<byte> trak))
            {
                if (TryFindBox(trak, "tkhd", out ReadOnlySpan<byte> tkhd) && tkhd.Length >= 16)
                {
                    byte ver = tkhd[0];
                    if (ver == 1 ? tkhd.Length >= 24 : tkhd.Length >= 16)
                    {
                        info.TrackId = ver == 1 ? ReadU32(tkhd, 20) : ReadU32(tkhd, 12);
                    }

                    int wOff = ver == 1 ? 88 : 76;
                    if (wOff + 8 <= tkhd.Length)
                    {
                        info.Width = ReadU32(tkhd, wOff) >> 16;
                        info.Height = ReadU32(tkhd, wOff + 4) >> 16;
                    }
                }

                if (TryFindBox(trak, "mdia", out ReadOnlySpan<byte> mdia))
                {
                    if (TryFindBox(mdia, "mdhd", out ReadOnlySpan<byte> mdhd) && mdhd.Length >= 16)
                    {
                        byte mdVer = mdhd[0];
                        if (mdVer == 1 ? mdhd.Length >= 24 : mdhd.Length >= 16)
                        {
                            info.Timescale = mdVer == 1 ? ReadU32(mdhd, 20) : ReadU32(mdhd, 12);
                        }
                    }

                    if (TryFindBox(mdia, "hdlr", out ReadOnlySpan<byte> hdlr) && hdlr.Length >= 12)
                    {
                        uint handlerType = ReadU32(hdlr, 8);
                        info.IsVideo = handlerType == FourCc("vide");
                        info.IsAudio = handlerType == FourCc("soun");
                    }

                    if (TryFindBox(mdia, "minf", out ReadOnlySpan<byte> minf)
                        && TryFindBox(minf, "stbl", out ReadOnlySpan<byte> stbl)
                        && TryFindBox(stbl, "stsd", out ReadOnlySpan<byte> stsd))
                    {
                        info.StsdPayload = stsd.ToArray();
                        if (info.IsVideo && (info.Width == 0 || info.Height == 0) && stsd.Length >= 44)
                        {
                            info.Width = ReadU16(stsd, 8 + 32);
                            info.Height = ReadU16(stsd, 8 + 34);
                        }
                    }
                }
            }

            if (TryFindBox(moov, "mvex", out ReadOnlySpan<byte> mvex)
                && TryFindBox(mvex, "trex", out ReadOnlySpan<byte> trex)
                && trex.Length >= 24)
            {
                info.DefaultSampleDuration = ReadU32(trex, 12);
                info.DefaultSampleSize = ReadU32(trex, 16);
                info.DefaultSampleFlags = ReadU32(trex, 20);
            }

            if (info.Timescale == 0 || info.StsdPayload == null || info.StsdPayload.Length < 16)
            {
                throw new InvalidDataException("fMP4 init segment missing timescale or stsd.");
            }

            return info;
        }

        public static List<SidxSegment> ParseSidx(byte[] sidxBytes, long sidxRangeEndInclusive)
        {
            if (sidxBytes == null || sidxBytes.Length < 24)
            {
                throw new InvalidDataException("fMP4 sidx payload is empty.");
            }

            if (!TryFindBox(sidxBytes, "sidx", out ReadOnlySpan<byte> sidx) || sidx.Length < 24)
            {
                throw new InvalidDataException("fMP4 index range missing valid sidx box.");
            }

            byte version = sidx[0];
            if (version != 0 && sidx.Length < 32)
            {
                throw new InvalidDataException("fMP4 v1 sidx box truncated.");
            }

            uint timescale = ReadU32(sidx, 8);
            if (timescale == 0)
            {
                throw new InvalidDataException("sidx timescale is zero.");
            }

            ulong earliestPts;
            ulong firstOffset;
            int offset;
            if (version == 0)
            {
                earliestPts = ReadU32(sidx, 12);
                firstOffset = ReadU32(sidx, 16);
                offset = 20;
            }
            else
            {
                earliestPts = ReadU64(sidx, 12);
                firstOffset = ReadU64(sidx, 20);
                offset = 28;
            }

            // 跳过 reserved(2) 后读 reference_count(2)
            ushort refCount = ReadU16(sidx, offset + 2);
            offset += 4;

            List<SidxSegment> result = new List<SidxSegment>(refCount);
            long cursorByte = sidxRangeEndInclusive + 1L + (long)firstOffset;
            ulong cursorTime = earliestPts;

            for (int i = 0; i < refCount && offset + 12 <= sidx.Length; i++)
            {
                uint refInfo = ReadU32(sidx, offset);
                uint subDuration = ReadU32(sidx, offset + 4);
                offset += 12;

                bool isSidxRef = (refInfo & 0x80000000u) != 0;
                long refSize = refInfo & 0x7FFFFFFFu;
                if (refSize <= 0)
                {
                    continue;
                }

                if (!isSidxRef)
                {
                    double startSec = (double)cursorTime / timescale;
                    double durSec = (double)subDuration / timescale;
                    result.Add(new SidxSegment(result.Count, startSec, durSec, cursorByte, cursorByte + refSize - 1L));
                }

                cursorByte += refSize;
                cursorTime += subDuration;
            }

            return result;
        }

        public static List<Fmp4Sample> ParseMediaFragments(byte[] fragmentBytes, Fmp4InitInfo init, long fragmentFileOffset = 0)
        {
            List<Fmp4Sample> samples = new List<Fmp4Sample>();
            if (fragmentBytes == null || fragmentBytes.Length < 16)
            {
                return samples;
            }

            ReadOnlySpan<byte> span = fragmentBytes;
            int pos = 0;
            long runningDts = 0;

            while (pos + 8 <= span.Length)
            {
                if (!ReadBoxHeader(span, pos, out uint boxType, out long boxSize, out int headerSize))
                {
                    break;
                }

                if (boxSize < headerSize || boxSize > span.Length - pos)
                {
                    break;
                }

                int nextPos = pos + (int)boxSize;

                if (boxType == FourCc("moof"))
                {
                    int moofOffset = pos;
                    int defaultMdatDataOffset = -1;
                    if (nextPos + 8 <= span.Length
                        && ReadBoxHeader(span, nextPos, out uint nextType, out long nextSize, out int nextHeader)
                        && nextType == FourCc("mdat")
                        && nextSize >= nextHeader)
                    {
                        defaultMdatDataOffset = nextPos + nextHeader;
                    }

                    ReadOnlySpan<byte> moofPayload = span.Slice(pos + headerSize, (int)boxSize - headerSize);
                    ParseMoofSamples(fragmentBytes, moofOffset, defaultMdatDataOffset, fragmentFileOffset, moofPayload, init, ref runningDts, samples);
                }

                pos = nextPos;
            }

            return samples;
        }

        private static void ParseMoofSamples(
            byte[] fullBuffer,
            int moofOffset,
            int defaultMdatDataOffset,
            long fragmentFileOffset,
            ReadOnlySpan<byte> moofPayload,
            Fmp4InitInfo init,
            ref long runningDts,
            List<Fmp4Sample> output)
        {
            int pos = 0;
            while (pos + 8 <= moofPayload.Length)
            {
                if (!ReadBoxHeader(moofPayload, pos, out uint boxType, out long boxSize, out int headerSize))
                {
                    break;
                }

                if (boxSize < headerSize || boxSize > moofPayload.Length - pos)
                {
                    break;
                }

                int nextPos = pos + (int)boxSize;

                if (boxType == FourCc("traf"))
                {
                    ReadOnlySpan<byte> traf = moofPayload.Slice(pos + headerSize, (int)boxSize - headerSize);
                    ParseTraf(fullBuffer, moofOffset, defaultMdatDataOffset, fragmentFileOffset, traf, init, ref runningDts, output);
                }

                pos = nextPos;
            }
        }

        private static void ParseTraf(
            byte[] fullBuffer,
            int moofOffset,
            int defaultMdatDataOffset,
            long fragmentFileOffset,
            ReadOnlySpan<byte> traf,
            Fmp4InitInfo init,
            ref long runningDts,
            List<Fmp4Sample> output)
        {
            long baseDataOffset = moofOffset;
            bool hasExplicitBaseOffset = false;
            uint defDuration = init.DefaultSampleDuration;
            uint defSize = init.DefaultSampleSize;
            uint defFlags = init.DefaultSampleFlags;

            if (TryFindBox(traf, "tfhd", out ReadOnlySpan<byte> tfhd) && tfhd.Length >= 8)
            {
                uint flags = ReadU24(tfhd, 1);
                int off = 8;
                if ((flags & 0x000001u) != 0 && off + 8 <= tfhd.Length)
                {
                    baseDataOffset = (long)ReadU64(tfhd, off) - fragmentFileOffset;
                    hasExplicitBaseOffset = true;
                    off += 8;
                }
                if ((flags & 0x000002u) != 0) off += 4;
                if ((flags & 0x000008u) != 0 && off + 4 <= tfhd.Length)
                {
                    defDuration = ReadU32(tfhd, off);
                    off += 4;
                }
                if ((flags & 0x000010u) != 0 && off + 4 <= tfhd.Length)
                {
                    defSize = ReadU32(tfhd, off);
                    off += 4;
                }
                if ((flags & 0x000020u) != 0 && off + 4 <= tfhd.Length)
                {
                    defFlags = ReadU32(tfhd, off);
                }
            }

            if (TryFindBox(traf, "tfdt", out ReadOnlySpan<byte> tfdt) && tfdt.Length >= 8)
            {
                byte version = tfdt[0];
                runningDts = version == 1 && tfdt.Length >= 12 ? (long)ReadU64(tfdt, 4) : ReadU32(tfdt, 4);
            }

            int pos = 0;
            while (pos + 8 <= traf.Length)
            {
                if (!ReadBoxHeader(traf, pos, out uint boxType, out long boxSize, out int headerSize))
                {
                    break;
                }

                if (boxSize < headerSize || boxSize > traf.Length - pos)
                {
                    break;
                }

                int nextPos = pos + (int)boxSize;

                if (boxType == FourCc("trun"))
                {
                    ReadOnlySpan<byte> trun = traf.Slice(pos + headerSize, (int)boxSize - headerSize);
                    ParseTrun(fullBuffer, baseDataOffset, hasExplicitBaseOffset, defaultMdatDataOffset, defDuration, defSize, defFlags, init.IsAudio, trun, ref runningDts, output);
                }

                pos = nextPos;
            }
        }

        private static void ParseTrun(
            byte[] fullBuffer,
            long baseDataOffset,
            bool hasExplicitBaseOffset,
            int defaultMdatDataOffset,
            uint defDuration,
            uint defSize,
            uint defFlags,
            bool isAudio,
            ReadOnlySpan<byte> trun,
            ref long runningDts,
            List<Fmp4Sample> output)
        {
            if (trun.Length < 8)
            {
                return;
            }

            byte version = trun[0];
            uint flags = ReadU24(trun, 1);
            uint sampleCount = ReadU32(trun, 4);
            int off = 8;

            bool hasDataOffset = (flags & 0x000001u) != 0;
            int dataOffset = 0;
            if (hasDataOffset && off + 4 <= trun.Length)
            {
                dataOffset = ReadI32(trun, off);
                off += 4;
            }

            bool hasFirstFlags = (flags & 0x000004u) != 0;
            uint firstFlags = defFlags;
            if (hasFirstFlags && off + 4 <= trun.Length)
            {
                firstFlags = ReadU32(trun, off);
                off += 4;
            }

            bool hasDuration = (flags & 0x000100u) != 0;
            bool hasSize = (flags & 0x000200u) != 0;
            bool hasFlags = (flags & 0x000400u) != 0;
            bool hasCto = (flags & 0x000800u) != 0;

            long dataCursor = hasDataOffset
                ? (baseDataOffset + dataOffset)
                : (!hasExplicitBaseOffset && defaultMdatDataOffset >= 0 ? defaultMdatDataOffset : baseDataOffset);
            for (uint i = 0; i < sampleCount; i++)
            {
                uint duration = hasDuration && off + 4 <= trun.Length ? ReadU32(trun, off) : defDuration;
                if (hasDuration) off += 4;

                uint size = hasSize && off + 4 <= trun.Length ? ReadU32(trun, off) : defSize;
                if (hasSize) off += 4;

                uint sampleFlags = defFlags;
                if (hasFlags && off + 4 <= trun.Length)
                {
                    sampleFlags = ReadU32(trun, off);
                    off += 4;
                }
                else if (i == 0 && hasFirstFlags)
                {
                    sampleFlags = firstFlags;
                }

                int cto = 0;
                if (hasCto && off + 4 <= trun.Length)
                {
                    cto = version == 0 ? (int)ReadU32(trun, off) : ReadI32(trun, off);
                    off += 4;
                }

                if (size > 0 && dataCursor >= 0 && dataCursor + size <= fullBuffer.Length)
                {
                    byte[] sampleData = new byte[size];
                    Buffer.BlockCopy(fullBuffer, (int)dataCursor, sampleData, 0, (int)size);
                    bool isNonSync = (sampleFlags & 0x00010000u) != 0;
                    bool isSync = isAudio || !isNonSync;

                    output.Add(new Fmp4Sample
                    {
                        Dts = runningDts,
                        Cto = cto,
                        Duration = duration > 0 ? duration : 1u,
                        IsSync = isSync,
                        Data = sampleData
                    });
                }

                dataCursor += size;
                runningDts += duration;
            }
        }

        // 将单切片视频/音频样本零重编码混流为标准 FastStart MP4 (ftyp + moov + mdat)。
        public static double MuxSliceToFile(
            string outputPath,
            Fmp4InitInfo videoInit,
            List<Fmp4Sample> videoSamples,
            Fmp4InitInfo audioInit,
            List<Fmp4Sample> audioSamples)
        {
            if (videoInit == null || videoSamples == null || videoSamples.Count == 0)
            {
                throw new InvalidDataException("Cannot mux empty video slice.");
            }

            long videoStartDts = videoSamples[0].Dts;
            double sliceStartSec = (double)videoStartDts / videoInit.Timescale;
            long videoTotalTicks = 0;
            for (int i = 0; i < videoSamples.Count; i++)
            {
                videoTotalTicks += videoSamples[i].Duration;
            }

            double sliceDurationSec = (double)videoTotalTicks / videoInit.Timescale;

            // 用半开中点区间 [sliceStart, sliceEnd) 归属音频帧，保证每帧 AAC 严格仅落入一片，杜绝切段重叠重音。
            List<Fmp4Sample> alignedAudio = null;
            if (audioInit != null && audioSamples != null && audioSamples.Count > 0)
            {
                alignedAudio = new List<Fmp4Sample>(audioSamples.Count);
                double windowStart = sliceStartSec;
                double windowEnd = sliceStartSec + sliceDurationSec;
                for (int i = 0; i < audioSamples.Count; i++)
                {
                    Fmp4Sample s = audioSamples[i];
                    double sMid = (s.Dts + s.Duration * 0.5) / audioInit.Timescale;
                    if (sMid >= windowStart && sMid < windowEnd)
                    {
                        alignedAudio.Add(s);
                    }
                }
            }

            byte[] ftypBox = BuildFtypBox();
            bool hasAudio = alignedAudio != null && alignedAudio.Count > 0;

            long videoBytesLen = 0;
            for (int i = 0; i < videoSamples.Count; i++) videoBytesLen += videoSamples[i].Data.Length;
            long audioBytesLen = 0;
            if (hasAudio)
            {
                for (int i = 0; i < alignedAudio.Count; i++) audioBytesLen += alignedAudio[i].Data.Length;
            }

            // 第一遍用占位偏移构建 moov 以精确测定 moov 字节长度，再第二遍写入真实 mdat 绝对偏移。
            byte[] probeMoov = BuildMoovBox(videoInit, videoSamples, 0, hasAudio ? audioInit : null, hasAudio ? alignedAudio : null, 0, sliceDurationSec);
            long mdatHeaderSize = 8;
            long totalMdatPayload = videoBytesLen + audioBytesLen;
            if (totalMdatPayload + 8 > uint.MaxValue)
            {
                mdatHeaderSize = 16;
            }

            long videoChunkOffset = ftypBox.Length + probeMoov.Length + mdatHeaderSize;
            long audioChunkOffset = videoChunkOffset + videoBytesLen;

            byte[] finalMoov = BuildMoovBox(videoInit, videoSamples, videoChunkOffset, hasAudio ? audioInit : null, hasAudio ? alignedAudio : null, audioChunkOffset, sliceDurationSec);
            if (finalMoov.Length != probeMoov.Length)
            {
                videoChunkOffset = ftypBox.Length + finalMoov.Length + mdatHeaderSize;
                audioChunkOffset = videoChunkOffset + videoBytesLen;
                finalMoov = BuildMoovBox(videoInit, videoSamples, videoChunkOffset, hasAudio ? audioInit : null, hasAudio ? alignedAudio : null, audioChunkOffset, sliceDurationSec);
            }

            using (FileStream fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                fs.Write(ftypBox, 0, ftypBox.Length);
                fs.Write(finalMoov, 0, finalMoov.Length);

                if (mdatHeaderSize == 8)
                {
                    Span<byte> mdatHdr = stackalloc byte[8];
                    BinaryPrimitives.WriteUInt32BigEndian(mdatHdr, (uint)(totalMdatPayload + 8));
                    BinaryPrimitives.WriteUInt32BigEndian(mdatHdr.Slice(4), FourCc("mdat"));
                    fs.Write(mdatHdr);
                }
                else
                {
                    Span<byte> mdatHdr = stackalloc byte[16];
                    BinaryPrimitives.WriteUInt32BigEndian(mdatHdr, 1u);
                    BinaryPrimitives.WriteUInt32BigEndian(mdatHdr.Slice(4), FourCc("mdat"));
                    BinaryPrimitives.WriteUInt64BigEndian(mdatHdr.Slice(8), (ulong)(totalMdatPayload + 16));
                    fs.Write(mdatHdr);
                }

                for (int i = 0; i < videoSamples.Count; i++)
                {
                    byte[] data = videoSamples[i].Data;
                    fs.Write(data, 0, data.Length);
                }

                if (hasAudio)
                {
                    for (int i = 0; i < alignedAudio.Count; i++)
                    {
                        byte[] data = alignedAudio[i].Data;
                        fs.Write(data, 0, data.Length);
                    }
                }

                fs.Flush();
            }

            return sliceDurationSec;
        }

        private static byte[] BuildFtypBox()
        {
            using (MemoryStream ms = new MemoryStream(32))
            {
                WriteU32(ms, FourCc("isom"));
                WriteU32(ms, 0x200u);
                WriteU32(ms, FourCc("isom"));
                WriteU32(ms, FourCc("iso2"));
                WriteU32(ms, FourCc("avc1"));
                WriteU32(ms, FourCc("mp41"));
                return WrapBox("ftyp", ms.ToArray());
            }
        }

        private static byte[] BuildMoovBox(
            Fmp4InitInfo videoInit,
            List<Fmp4Sample> videoSamples,
            long videoChunkOffset,
            Fmp4InitInfo audioInit,
            List<Fmp4Sample> audioSamples,
            long audioChunkOffset,
            double sliceDurationSec)
        {
            const uint movieTimescale = 1000u;
            uint movieDuration = (uint)Math.Max(1, Math.Round(sliceDurationSec * movieTimescale));
            uint nextTrackId = audioInit != null ? 3u : 2u;

            using (MemoryStream ms = new MemoryStream(4096))
            {
                WriteBytes(ms, BuildMvhdBox(movieTimescale, movieDuration, nextTrackId));
                WriteBytes(ms, BuildTrakBox(1u, videoInit, videoSamples, videoChunkOffset, movieDuration, isVideo: true));
                if (audioInit != null && audioSamples != null && audioSamples.Count > 0)
                {
                    WriteBytes(ms, BuildTrakBox(2u, audioInit, audioSamples, audioChunkOffset, movieDuration, isVideo: false));
                }

                return WrapBox("moov", ms.ToArray());
            }
        }

        private static byte[] BuildMvhdBox(uint timescale, uint duration, uint nextTrackId)
        {
            using (MemoryStream ms = new MemoryStream(100))
            {
                WriteU32(ms, 0u); // version 0 + flags
                WriteU32(ms, 0u); // creation
                WriteU32(ms, 0u); // modification
                WriteU32(ms, timescale);
                WriteU32(ms, duration);
                WriteU32(ms, 0x00010000u); // rate 1.0
                WriteU16(ms, 0x0100); // volume 1.0
                WriteZeros(ms, 10);
                WriteIdentityMatrix(ms);
                WriteZeros(ms, 24);
                WriteU32(ms, nextTrackId);
                return WrapBox("mvhd", ms.ToArray());
            }
        }

        private static byte[] BuildTrakBox(
            uint trackId,
            Fmp4InitInfo init,
            List<Fmp4Sample> samples,
            long chunkOffset,
            uint movieDuration,
            bool isVideo)
        {
            long mediaDuration = 0;
            for (int i = 0; i < samples.Count; i++) mediaDuration += samples[i].Duration;

            using (MemoryStream ms = new MemoryStream(2048))
            {
                WriteBytes(ms, BuildTkhdBox(trackId, movieDuration, isVideo ? init.Width : 0u, isVideo ? init.Height : 0u, isVideo));
                WriteBytes(ms, BuildMdiaBox(init, samples, chunkOffset, (ulong)mediaDuration, isVideo));
                return WrapBox("trak", ms.ToArray());
            }
        }

        private static byte[] BuildTkhdBox(uint trackId, uint duration, uint width, uint height, bool isVideo)
        {
            using (MemoryStream ms = new MemoryStream(88))
            {
                WriteU32(ms, 0x00000003u); // version 0, enabled | in_movie
                WriteU32(ms, 0u);
                WriteU32(ms, 0u);
                WriteU32(ms, trackId);
                WriteU32(ms, 0u);
                WriteU32(ms, duration);
                WriteZeros(ms, 8);
                WriteU16(ms, 0);
                WriteU16(ms, 0);
                WriteU16(ms, isVideo ? (ushort)0 : (ushort)0x0100);
                WriteU16(ms, 0);
                WriteIdentityMatrix(ms);
                WriteU32(ms, width << 16);
                WriteU32(ms, height << 16);
                return WrapBox("tkhd", ms.ToArray());
            }
        }

        private static byte[] BuildMdiaBox(Fmp4InitInfo init, List<Fmp4Sample> samples, long chunkOffset, ulong mediaDuration, bool isVideo)
        {
            using (MemoryStream ms = new MemoryStream(2048))
            {
                WriteBytes(ms, BuildMdhdBox(init.Timescale, mediaDuration));
                WriteBytes(ms, BuildHdlrBox(isVideo ? "vide" : "soun", isVideo ? "VideoHandler" : "SoundHandler"));
                WriteBytes(ms, BuildMinfBox(init, samples, chunkOffset, isVideo));
                return WrapBox("mdia", ms.ToArray());
            }
        }

        private static byte[] BuildMdhdBox(uint timescale, ulong duration)
        {
            using (MemoryStream ms = new MemoryStream(36))
            {
                WriteU32(ms, 0u); // version 0
                WriteU32(ms, 0u);
                WriteU32(ms, 0u);
                WriteU32(ms, timescale);
                WriteU32(ms, (uint)Math.Min(duration, uint.MaxValue));
                WriteU16(ms, 0x55C4); // und
                WriteU16(ms, 0);
                return WrapBox("mdhd", ms.ToArray());
            }
        }

        private static byte[] BuildHdlrBox(string handlerType, string name)
        {
            using (MemoryStream ms = new MemoryStream(48))
            {
                WriteU32(ms, 0u);
                WriteU32(ms, 0u);
                WriteU32(ms, FourCc(handlerType));
                WriteZeros(ms, 12);
                byte[] nameBytes = Encoding.ASCII.GetBytes(name);
                ms.Write(nameBytes, 0, nameBytes.Length);
                ms.WriteByte(0);
                return WrapBox("hdlr", ms.ToArray());
            }
        }

        private static byte[] BuildMinfBox(Fmp4InitInfo init, List<Fmp4Sample> samples, long chunkOffset, bool isVideo)
        {
            using (MemoryStream ms = new MemoryStream(2048))
            {
                if (isVideo)
                {
                    byte[] vmhd = new byte[12];
                    vmhd[3] = 1; // flags=1
                    WriteBytes(ms, WrapBox("vmhd", vmhd));
                }
                else
                {
                    WriteBytes(ms, WrapBox("smhd", new byte[8]));
                }

                WriteBytes(ms, BuildDinfBox());
                WriteBytes(ms, BuildStblBox(init, samples, chunkOffset, isVideo));
                return WrapBox("minf", ms.ToArray());
            }
        }

        private static byte[] BuildDinfBox()
        {
            byte[] urlBox = WrapBox("url ", new byte[] { 0, 0, 0, 1 });
            using (MemoryStream dref = new MemoryStream(16 + urlBox.Length))
            {
                WriteU32(dref, 0u);
                WriteU32(dref, 1u);
                WriteBytes(dref, urlBox);
                return WrapBox("dinf", WrapBox("dref", dref.ToArray()));
            }
        }

        private static byte[] BuildStblBox(Fmp4InitInfo init, List<Fmp4Sample> samples, long chunkOffset, bool isVideo)
        {
            using (MemoryStream ms = new MemoryStream(2048))
            {
                // 1. stsd：直接复用 fMP4 init 里的原始 SampleDescription（含 avcC/hvcC/av1C/esds）
                WriteBytes(ms, WrapBox("stsd", init.StsdPayload));

                // 2. stts（RLE 合并相同 duration）
                WriteBytes(ms, BuildSttsBox(samples));

                // 3. ctts（若有非零 composition time offset）
                byte[] ctts = BuildCttsBox(samples);
                if (ctts != null)
                {
                    WriteBytes(ms, ctts);
                }

                // 4. stss（仅视频轨写入关键帧列表）
                if (isVideo)
                {
                    WriteBytes(ms, BuildStssBox(samples));
                }

                // 5. stsc（全部样本归入 1 个连续 chunk）
                using (MemoryStream stsc = new MemoryStream(20))
                {
                    WriteU32(stsc, 0u);
                    WriteU32(stsc, 1u);
                    WriteU32(stsc, 1u);
                    WriteU32(stsc, (uint)samples.Count);
                    WriteU32(stsc, 1u);
                    WriteBytes(ms, WrapBox("stsc", stsc.ToArray()));
                }

                // 6. stsz
                using (MemoryStream stsz = new MemoryStream(12 + samples.Count * 4))
                {
                    WriteU32(stsz, 0u);
                    WriteU32(stsz, 0u);
                    WriteU32(stsz, (uint)samples.Count);
                    for (int i = 0; i < samples.Count; i++)
                    {
                        WriteU32(stsz, (uint)samples[i].Data.Length);
                    }
                    WriteBytes(ms, WrapBox("stsz", stsz.ToArray()));
                }

                // 7. co64（固定 8 字节偏移保证两遍探测 moov 长度 100% 恒定）
                using (MemoryStream co64 = new MemoryStream(16))
                {
                    WriteU32(co64, 0u);
                    WriteU32(co64, 1u);
                    WriteU64(co64, (ulong)chunkOffset);
                    WriteBytes(ms, WrapBox("co64", co64.ToArray()));
                }

                return WrapBox("stbl", ms.ToArray());
            }
        }

        private static byte[] BuildSttsBox(List<Fmp4Sample> samples)
        {
            List<(uint count, uint delta)> runs = new List<(uint, uint)>();
            for (int i = 0; i < samples.Count; i++)
            {
                uint delta = samples[i].Duration;
                if (runs.Count > 0 && runs[runs.Count - 1].delta == delta)
                {
                    var last = runs[runs.Count - 1];
                    runs[runs.Count - 1] = (last.count + 1u, delta);
                }
                else
                {
                    runs.Add((1u, delta));
                }
            }

            using (MemoryStream ms = new MemoryStream(8 + runs.Count * 8))
            {
                WriteU32(ms, 0u);
                WriteU32(ms, (uint)runs.Count);
                for (int i = 0; i < runs.Count; i++)
                {
                    WriteU32(ms, runs[i].count);
                    WriteU32(ms, runs[i].delta);
                }
                return WrapBox("stts", ms.ToArray());
            }
        }

        private static byte[] BuildCttsBox(List<Fmp4Sample> samples)
        {
            bool anyNonZero = false;
            for (int i = 0; i < samples.Count; i++)
            {
                if (samples[i].Cto != 0)
                {
                    anyNonZero = true;
                    break;
                }
            }

            if (!anyNonZero)
            {
                return null;
            }

            List<(uint count, int offset)> runs = new List<(uint, int)>();
            for (int i = 0; i < samples.Count; i++)
            {
                int cto = samples[i].Cto;
                if (runs.Count > 0 && runs[runs.Count - 1].offset == cto)
                {
                    var last = runs[runs.Count - 1];
                    runs[runs.Count - 1] = (last.count + 1u, cto);
                }
                else
                {
                    runs.Add((1u, cto));
                }
            }

            using (MemoryStream ms = new MemoryStream(8 + runs.Count * 8))
            {
                WriteU32(ms, 0x01000000u); // version 1 (signed int32 offset)
                WriteU32(ms, (uint)runs.Count);
                for (int i = 0; i < runs.Count; i++)
                {
                    WriteU32(ms, runs[i].count);
                    WriteI32(ms, runs[i].offset);
                }
                return WrapBox("ctts", ms.ToArray());
            }
        }

        private static byte[] BuildStssBox(List<Fmp4Sample> samples)
        {
            List<uint> syncIndices = new List<uint>();
            for (int i = 0; i < samples.Count; i++)
            {
                if (samples[i].IsSync || i == 0)
                {
                    syncIndices.Add((uint)(i + 1));
                }
            }

            using (MemoryStream ms = new MemoryStream(8 + syncIndices.Count * 4))
            {
                WriteU32(ms, 0u);
                WriteU32(ms, (uint)syncIndices.Count);
                for (int i = 0; i < syncIndices.Count; i++)
                {
                    WriteU32(ms, syncIndices[i]);
                }
                return WrapBox("stss", ms.ToArray());
            }
        }

        private static bool TryFindBox(ReadOnlySpan<byte> container, string fourCc, out ReadOnlySpan<byte> payload)
        {
            uint target = FourCc(fourCc);
            int pos = 0;
            while (pos + 8 <= container.Length)
            {
                if (!ReadBoxHeader(container, pos, out uint type, out long size, out int headerSize))
                {
                    break;
                }

                if (size < headerSize || size > container.Length - pos)
                {
                    break;
                }

                if (type == target)
                {
                    payload = container.Slice(pos + headerSize, (int)size - headerSize);
                    return true;
                }

                pos += (int)size;
            }

            payload = default;
            return false;
        }

        private static bool ReadBoxHeader(ReadOnlySpan<byte> span, int offset, out uint type, out long size, out int headerSize)
        {
            type = 0;
            size = 0;
            headerSize = 8;
            if (offset + 8 > span.Length)
            {
                return false;
            }

            uint size32 = ReadU32(span, offset);
            type = ReadU32(span, offset + 4);
            if (size32 == 1)
            {
                if (offset + 16 > span.Length) return false;
                size = (long)ReadU64(span, offset + 8);
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                size = span.Length - offset;
                headerSize = 8;
            }
            else
            {
                size = size32;
                headerSize = 8;
            }

            return size >= headerSize;
        }

        private static byte[] WrapBox(string fourCc, byte[] payload)
        {
            byte[] box = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(4, 4), FourCc(fourCc));
            Buffer.BlockCopy(payload, 0, box, 8, payload.Length);
            return box;
        }

        private static uint FourCc(string s)
        {
            return ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];
        }

        private static ushort ReadU16(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadUInt16BigEndian(s.Slice(offset, 2));
        private static uint ReadU24(ReadOnlySpan<byte> s, int offset) => ((uint)s[offset] << 16) | ((uint)s[offset + 1] << 8) | s[offset + 2];
        private static uint ReadU32(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadUInt32BigEndian(s.Slice(offset, 4));
        private static int ReadI32(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadInt32BigEndian(s.Slice(offset, 4));
        private static ulong ReadU64(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadUInt64BigEndian(s.Slice(offset, 8));

        private static void WriteU16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteI32(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        private static void WriteU64(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); s.Write(b); }
        private static void WriteBytes(Stream s, byte[] b) => s.Write(b, 0, b.Length);
        private static void WriteZeros(Stream s, int count) { for (int i = 0; i < count; i++) s.WriteByte(0); }

        private static void WriteIdentityMatrix(Stream s)
        {
            WriteU32(s, 0x00010000u); WriteU32(s, 0u); WriteU32(s, 0u);
            WriteU32(s, 0u); WriteU32(s, 0x00010000u); WriteU32(s, 0u);
            WriteU32(s, 0u); WriteU32(s, 0u); WriteU32(s, 0x40000000u);
        }
    }
}
