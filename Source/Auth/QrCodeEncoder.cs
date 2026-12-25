using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace NivarianBilibiliUplink
{
    // 纯 C# 本机离线 ISO/IEC 18004 QR Code 编码器（Version 1–10，Byte 模式，ECC Level L，支持最多 271 字节）。
    // 100% 本地生成点阵，绝不把登录二维码链接发送给任何第三方在线生码服务。
    public static class QrCodeEncoder
    {
        private readonly struct VersionSpec
        {
            public readonly int Version;
            public readonly int TotalCodewords;
            public readonly int EcCodewordsPerBlock;
            public readonly int Group1Blocks;
            public readonly int Group1DataCodewords;
            public readonly int Group2Blocks;
            public readonly int Group2DataCodewords;
            public readonly int[] AlignmentCenters;

            public int DataCodewords => Group1Blocks * Group1DataCodewords + Group2Blocks * Group2DataCodewords;

            public VersionSpec(int version, int total, int ecPerBlock, int g1Blocks, int g1Data, int g2Blocks, int g2Data, int[] align)
            {
                Version = version;
                TotalCodewords = total;
                EcCodewordsPerBlock = ecPerBlock;
                Group1Blocks = g1Blocks;
                Group1DataCodewords = g1Data;
                Group2Blocks = g2Blocks;
                Group2DataCodewords = g2Data;
                AlignmentCenters = align;
            }
        }

        // ISO/IEC 18004 表 9（ECC Level L，Version 1–10）
        private static readonly VersionSpec[] Specs =
        {
            new VersionSpec(1,  26,  7, 1, 19, 0,  0, Array.Empty<int>()),
            new VersionSpec(2,  44, 10, 1, 34, 0,  0, new[] { 6, 18 }),
            new VersionSpec(3,  70, 15, 1, 55, 0,  0, new[] { 6, 22 }),
            new VersionSpec(4, 100, 20, 1, 80, 0,  0, new[] { 6, 26 }),
            new VersionSpec(5, 134, 26, 1, 108, 0, 0, new[] { 6, 30 }),
            new VersionSpec(6, 172, 18, 2, 68, 0,  0, new[] { 6, 34 }),
            new VersionSpec(7, 196, 20, 2, 78, 0,  0, new[] { 6, 22, 38 }),
            new VersionSpec(8, 242, 24, 2, 97, 0,  0, new[] { 6, 24, 42 }),
            new VersionSpec(9, 292, 30, 2, 116, 0, 0, new[] { 6, 26, 46 }),
            new VersionSpec(10, 346, 18, 2, 68, 2, 69, new[] { 6, 28, 50 })
        };

        // ECC Level L (01) 对应 Mask 0..7 的 15-bit Format Info（已异或 0x5412）
        private static readonly int[] FormatInfoLevelL =
        {
            0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976
        };

        // Version 7..10 的 18-bit Version Info BCH 码
        private static readonly int[] VersionInfoBits =
        {
            0x07C94, 0x085BC, 0x09A99, 0x0A4D3
        };

        private static readonly byte[] GfExp = new byte[512];
        private static readonly byte[] GfLog = new byte[256];

        static QrCodeEncoder()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                GfExp[i] = (byte)x;
                GfLog[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0)
                {
                    x ^= 0x11D;
                }
            }

            for (int i = 255; i < 512; i++)
            {
                GfExp[i] = GfExp[i - 255];
            }
        }

        public static bool[,] EncodeMatrix(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                throw new ArgumentException("QR payload cannot be empty.", nameof(text));
            }

            byte[] payload = Encoding.UTF8.GetBytes(text);
            VersionSpec spec = SelectVersion(payload.Length);
            byte[] dataCodewords = BuildDataCodewords(payload, spec);
            byte[] finalCodewords = InterleaveWithEcc(dataCodewords, spec);

            int size = spec.Version * 4 + 17;
            bool[,] bestMatrix = null;
            int bestPenalty = int.MaxValue;

            for (int mask = 0; mask < 8; mask++)
            {
                bool[,] modules = new bool[size, size];
                bool[,] reserved = new bool[size, size];
                DrawFunctionPatterns(modules, reserved, spec);
                PlaceDataBits(modules, reserved, finalCodewords, mask);
                DrawFormatBits(modules, FormatInfoLevelL[mask]);
                if (spec.Version >= 7)
                {
                    DrawVersionBits(modules, VersionInfoBits[spec.Version - 7]);
                }

                int penalty = ComputePenalty(modules);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMatrix = modules;
                }
            }

            return bestMatrix;
        }

        public static Texture2D CreateTexture(string text, int pixelsPerModule = 6, int quietZoneModules = 4)
        {
            bool[,] matrix = EncodeMatrix(text);
            int modules = matrix.GetLength(0);
            int totalModules = modules + quietZoneModules * 2;
            int texSize = totalModules * pixelsPerModule;

            Color32 white = new Color32(255, 255, 255, 255);
            Color32 black = new Color32(10, 14, 20, 255);
            Color32[] pixels = new Color32[texSize * texSize];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = white;
            }

            for (int row = 0; row < modules; row++)
            {
                for (int col = 0; col < modules; col++)
                {
                    if (!matrix[row, col])
                    {
                        continue;
                    }

                    int startX = (col + quietZoneModules) * pixelsPerModule;
                    // Unity Texture2D 像素数组 y=0 在底部，翻转行确保顶部朝上。
                    int startY = (totalModules - 1 - (row + quietZoneModules)) * pixelsPerModule;
                    for (int dy = 0; dy < pixelsPerModule; dy++)
                    {
                        int rowOffset = (startY + dy) * texSize + startX;
                        for (int dx = 0; dx < pixelsPerModule; dx++)
                        {
                            pixels[rowOffset + dx] = black;
                        }
                    }
                }
            }

            Texture2D tex = new Texture2D(texSize, texSize, TextureFormat.RGBA32, false)
            {
                name = "NBU_BilibiliLoginQR",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        private static VersionSpec SelectVersion(int byteLength)
        {
            for (int i = 0; i < Specs.Length; i++)
            {
                VersionSpec spec = Specs[i];
                int countBits = spec.Version <= 9 ? 8 : 16;
                int totalBitsNeeded = 4 + countBits + byteLength * 8;
                if (totalBitsNeeded <= spec.DataCodewords * 8)
                {
                    return spec;
                }
            }

            throw new InvalidOperationException("QR payload too long (" + byteLength + " bytes).");
        }

        private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
        {
            List<bool> bits = new List<bool>(spec.DataCodewords * 8);
            AppendBits(bits, 0b0100, 4); // Byte mode
            AppendBits(bits, payload.Length, spec.Version <= 9 ? 8 : 16);
            for (int i = 0; i < payload.Length; i++)
            {
                AppendBits(bits, payload[i], 8);
            }

            int capacityBits = spec.DataCodewords * 8;
            int terminator = Math.Min(4, capacityBits - bits.Count);
            AppendBits(bits, 0, terminator);
            while (bits.Count % 8 != 0)
            {
                bits.Add(false);
            }

            byte[] result = new byte[spec.DataCodewords];
            int written = bits.Count / 8;
            for (int i = 0; i < written; i++)
            {
                byte value = 0;
                for (int b = 0; b < 8; b++)
                {
                    if (bits[i * 8 + b])
                    {
                        value |= (byte)(1 << (7 - b));
                    }
                }

                result[i] = value;
            }

            bool toggle = true;
            for (int i = written; i < result.Length; i++)
            {
                result[i] = toggle ? (byte)0xEC : (byte)0x11;
                toggle = !toggle;
            }

            return result;
        }

        private static byte[] InterleaveWithEcc(byte[] data, VersionSpec spec)
        {
            int totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
            byte[][] dataBlocks = new byte[totalBlocks][];
            byte[][] ecBlocks = new byte[totalBlocks][];
            byte[] generator = ComputeRsGenerator(spec.EcCodewordsPerBlock);

            int offset = 0;
            int maxDataLen = 0;
            for (int i = 0; i < totalBlocks; i++)
            {
                int len = i < spec.Group1Blocks ? spec.Group1DataCodewords : spec.Group2DataCodewords;
                byte[] block = new byte[len];
                Array.Copy(data, offset, block, 0, len);
                offset += len;
                dataBlocks[i] = block;
                ecBlocks[i] = ComputeRsRemainder(block, generator);
                if (len > maxDataLen) maxDataLen = len;
            }

            byte[] output = new byte[spec.TotalCodewords];
            int outIndex = 0;
            for (int col = 0; col < maxDataLen; col++)
            {
                for (int b = 0; b < totalBlocks; b++)
                {
                    if (col < dataBlocks[b].Length)
                    {
                        output[outIndex++] = dataBlocks[b][col];
                    }
                }
            }

            for (int col = 0; col < spec.EcCodewordsPerBlock; col++)
            {
                for (int b = 0; b < totalBlocks; b++)
                {
                    output[outIndex++] = ecBlocks[b][col];
                }
            }

            return output;
        }

        private static byte[] ComputeRsGenerator(int degree)
        {
            byte[] poly = { 1 };
            for (int i = 0; i < degree; i++)
            {
                byte[] next = new byte[poly.Length + 1];
                byte factor = GfExp[i];
                for (int j = 0; j < poly.Length; j++)
                {
                    next[j] ^= poly[j];
                    next[j + 1] ^= GfMul(poly[j], factor);
                }

                poly = next;
            }

            return poly;
        }

        private static byte[] ComputeRsRemainder(byte[] data, byte[] generator)
        {
            int ecLen = generator.Length - 1;
            byte[] remainder = new byte[ecLen];
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ remainder[0]);
                Array.Copy(remainder, 1, remainder, 0, ecLen - 1);
                remainder[ecLen - 1] = 0;
                if (factor != 0)
                {
                    for (int j = 0; j < ecLen; j++)
                    {
                        remainder[j] ^= GfMul(generator[j + 1], factor);
                    }
                }
            }

            return remainder;
        }

        private static byte GfMul(byte a, byte b)
        {
            return (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] reserved, VersionSpec spec)
        {
            int size = modules.GetLength(0);

            DrawFinderPattern(modules, reserved, 0, 0);
            DrawFinderPattern(modules, reserved, 0, size - 7);
            DrawFinderPattern(modules, reserved, size - 7, 0);

            // Timing patterns
            for (int i = 8; i < size - 8; i++)
            {
                bool dark = (i & 1) == 0;
                SetFunctionModule(modules, reserved, 6, i, dark);
                SetFunctionModule(modules, reserved, i, 6, dark);
            }

            // Alignment patterns
            int[] centers = spec.AlignmentCenters;
            for (int i = 0; i < centers.Length; i++)
            {
                for (int j = 0; j < centers.Length; j++)
                {
                    bool overlapsTopLeft = i == 0 && j == 0;
                    bool overlapsTopRight = i == 0 && j == centers.Length - 1;
                    bool overlapsBottomLeft = i == centers.Length - 1 && j == 0;
                    if (overlapsTopLeft || overlapsTopRight || overlapsBottomLeft)
                    {
                        continue;
                    }

                    DrawAlignmentPattern(modules, reserved, centers[i], centers[j]);
                }
            }

            // Dark module
            SetFunctionModule(modules, reserved, 4 * spec.Version + 9, 8, true);

            // Reserve format info areas
            for (int i = 0; i <= 8; i++)
            {
                if (i != 6)
                {
                    reserved[8, i] = true;
                    reserved[i, 8] = true;
                }
            }

            for (int i = size - 8; i < size; i++)
            {
                reserved[8, i] = true;
                reserved[i, 8] = true;
            }

            // Reserve version info areas for Version >= 7
            if (spec.Version >= 7)
            {
                for (int i = 0; i < 6; i++)
                {
                    for (int j = 0; j < 3; j++)
                    {
                        reserved[i, size - 11 + j] = true;
                        reserved[size - 11 + j, i] = true;
                    }
                }
            }
        }

        private static void DrawFinderPattern(bool[,] modules, bool[,] reserved, int top, int left)
        {
            int size = modules.GetLength(0);
            for (int r = -1; r <= 7; r++)
            {
                int y = top + r;
                if (y < 0 || y >= size) continue;
                for (int c = -1; c <= 7; c++)
                {
                    int x = left + c;
                    if (x < 0 || x >= size) continue;
                    bool inBorder = r >= 0 && r <= 6 && c >= 0 && c <= 6;
                    bool dark = inBorder && (r == 0 || r == 6 || c == 0 || c == 6 || (r >= 2 && r <= 4 && c >= 2 && c <= 4));
                    SetFunctionModule(modules, reserved, y, x, dark);
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] modules, bool[,] reserved, int centerRow, int centerCol)
        {
            for (int dr = -2; dr <= 2; dr++)
            {
                for (int dc = -2; dc <= 2; dc++)
                {
                    int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                    SetFunctionModule(modules, reserved, centerRow + dr, centerCol + dc, dist != 1);
                }
            }
        }

        private static void SetFunctionModule(bool[,] modules, bool[,] reserved, int row, int col, bool dark)
        {
            modules[row, col] = dark;
            reserved[row, col] = true;
        }

        private static void PlaceDataBits(bool[,] modules, bool[,] reserved, byte[] codewords, int mask)
        {
            int size = modules.GetLength(0);
            int bitIndex = 0;
            int totalBits = codewords.Length * 8;
            bool upward = true;

            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                {
                    right = 5;
                }

                for (int step = 0; step < size; step++)
                {
                    int row = upward ? (size - 1 - step) : step;
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int col = right - dx;
                        if (reserved[row, col])
                        {
                            continue;
                        }

                        bool bit = false;
                        if (bitIndex < totalBits)
                        {
                            bit = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                            bitIndex++;
                        }

                        if (ShouldInvert(mask, row, col))
                        {
                            bit = !bit;
                        }

                        modules[row, col] = bit;
                    }
                }

                upward = !upward;
            }
        }

        private static bool ShouldInvert(int mask, int row, int col)
        {
            switch (mask)
            {
                case 0: return ((row + col) & 1) == 0;
                case 1: return (row & 1) == 0;
                case 2: return col % 3 == 0;
                case 3: return (row + col) % 3 == 0;
                case 4: return (((row / 2) + (col / 3)) & 1) == 0;
                case 5: return ((row * col) % 2) + ((row * col) % 3) == 0;
                case 6: return ((((row * col) % 2) + ((row * col) % 3)) & 1) == 0;
                case 7: return ((((row + col) % 2) + ((row * col) % 3)) & 1) == 0;
                default: return false;
            }
        }

        private static void DrawFormatBits(bool[,] modules, int bits)
        {
            int size = modules.GetLength(0);
            // Bit 14 (MSB) -> Bit 0 (LSB)
            for (int i = 0; i <= 5; i++) modules[8, i] = ((bits >> (14 - i)) & 1) != 0;
            modules[8, 7] = ((bits >> 8) & 1) != 0;
            modules[8, 8] = ((bits >> 7) & 1) != 0;
            modules[7, 8] = ((bits >> 6) & 1) != 0;
            for (int i = 0; i <= 5; i++) modules[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;

            for (int i = 0; i < 7; i++) modules[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
            for (int i = 0; i < 8; i++) modules[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;
        }

        private static void DrawVersionBits(bool[,] modules, int bits)
        {
            int size = modules.GetLength(0);
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                modules[b, a] = bit;
                modules[a, b] = bit;
            }
        }

        private static int ComputePenalty(bool[,] m)
        {
            int size = m.GetLength(0);
            int penalty = 0;

            // Rule 1: 连续 5+ 同色
            for (int r = 0; r < size; r++)
            {
                int runRow = 1;
                int runCol = 1;
                for (int c = 1; c < size; c++)
                {
                    if (m[r, c] == m[r, c - 1])
                    {
                        runRow++;
                        if (runRow == 5) penalty += 3;
                        else if (runRow > 5) penalty += 1;
                    }
                    else runRow = 1;

                    if (m[c, r] == m[c - 1, r])
                    {
                        runCol++;
                        if (runCol == 5) penalty += 3;
                        else if (runCol > 5) penalty += 1;
                    }
                    else runCol = 1;
                }
            }

            // Rule 2: 2x2 同色块
            for (int r = 0; r < size - 1; r++)
            {
                for (int c = 0; c < size - 1; c++)
                {
                    bool v = m[r, c];
                    if (v == m[r, c + 1] && v == m[r + 1, c] && v == m[r + 1, c + 1])
                    {
                        penalty += 3;
                    }
                }
            }

            // Rule 3: 伪定位符模式 (10111010000 或 00001011101)
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c <= size - 11; c++)
                {
                    if (MatchesFinderLikeHorizontal(m, r, c)) penalty += 40;
                    if (MatchesFinderLikeVertical(m, c, r)) penalty += 40;
                }
            }

            // Rule 4: 黑白比例平衡
            int dark = 0;
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (m[r, c]) dark++;
                }
            }

            int total = size * size;
            int percent = dark * 100 / total;
            penalty += (Math.Abs(percent - 50) / 5) * 10;
            return penalty;
        }

        private static bool MatchesFinderLikeHorizontal(bool[,] m, int r, int c)
        {
            bool a = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6]
                && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
            bool b = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3]
                && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
            return a || b;
        }

        private static bool MatchesFinderLikeVertical(bool[,] m, int r, int c)
        {
            bool a = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c]
                && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
            bool b = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c]
                && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
            return a || b;
        }

        private static void AppendBits(List<bool> bits, int value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                bits.Add(((value >> i) & 1) != 0);
            }
        }
    }
}
