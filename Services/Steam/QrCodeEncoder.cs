using System;
using System.Collections.Generic;
using System.Text;

namespace HydraTorrent.Services.Steam
{
    public enum QrErrorCorrection
    {
        Low = 0,
        Medium = 1,
        Quartile = 2,
        High = 3
    }

    /// <summary>
    /// Minimal QR Code encoder (ISO/IEC 18004) for showing Steam's sign-in challenge: byte mode,
    /// versions 1–10 (up to 271 bytes at Low, 213 at Medium), automatic mask choice. The challenge
    /// URL is ~40 characters, so this needs no third-party library and never sends the sign-in URL to
    /// an online QR service.
    /// </summary>
    public static class QrCodeEncoder
    {
        public const int MaxVersion = 10;

        // Per version (index 1..10): EC codewords per block and number of blocks, for L, M, Q, H.
        private static readonly int[,] EccCodewordsPerBlock =
        {
            { -1,  7, 10, 15, 20, 26, 18, 20, 24, 30, 18 },   // Low
            { -1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 },   // Medium
            { -1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24 },   // Quartile
            { -1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28 }    // High
        };

        private static readonly int[,] NumErrorCorrectionBlocks =
        {
            { -1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4 },
            { -1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 },
            { -1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8 },
            { -1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8 }
        };

        // Format-information bits for each level (L=01, M=00, Q=11, H=10).
        private static readonly int[] FormatBits = { 1, 0, 3, 2 };

        /// <summary>Encodes UTF-8 text. Returns modules[y, x], true = dark, without a quiet zone.</summary>
        public static bool[,] Encode(string text, QrErrorCorrection ecl = QrErrorCorrection.Medium)
        {
            var data = Encoding.UTF8.GetBytes(text ?? "");
            int version = ChooseVersion(data.Length, ecl);
            var codewords = AddEccAndInterleave(BuildDataCodewords(data, version, ecl), version, ecl);
            return new Builder(version, ecl).Build(codewords);
        }

        /// <summary>Smallest version that fits, or throws.</summary>
        public static int ChooseVersion(int byteCount, QrErrorCorrection ecl)
        {
            for (int v = 1; v <= MaxVersion; v++)
            {
                int bits = 4 + CharCountBits(v) + byteCount * 8;
                if (bits <= NumDataCodewords(v, ecl) * 8) return v;
            }
            throw new ArgumentException($"Text too long for a version {MaxVersion} QR code ({byteCount} bytes).");
        }

        private static int CharCountBits(int version) => version <= 9 ? 8 : 16;

        public static int NumRawDataModules(int ver)
        {
            int result = (16 * ver + 128) * ver + 64;
            if (ver >= 2)
            {
                int numAlign = ver / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (ver >= 7) result -= 36;
            }
            return result;
        }

        public static int NumDataCodewords(int ver, QrErrorCorrection ecl) =>
            NumRawDataModules(ver) / 8
            - EccCodewordsPerBlock[(int)ecl, ver] * NumErrorCorrectionBlocks[(int)ecl, ver];

        private static byte[] BuildDataCodewords(byte[] data, int version, QrErrorCorrection ecl)
        {
            var bits = new List<bool>();
            void Append(int value, int length)
            {
                for (int i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
            }

            Append(0x4, 4);                              // byte mode
            Append(data.Length, CharCountBits(version));
            foreach (var b in data) Append(b, 8);

            int capacityBits = NumDataCodewords(version, ecl) * 8;
            Append(0, Math.Min(4, capacityBits - bits.Count));   // terminator
            Append(0, (8 - bits.Count % 8) % 8);                 // byte align
            for (int pad = 0xEC; bits.Count < capacityBits; pad ^= 0xEC ^ 0x11)
                Append(pad, 8);

            var result = new byte[bits.Count / 8];
            for (int i = 0; i < bits.Count; i++)
                if (bits[i]) result[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            return result;
        }

        private static byte[] AddEccAndInterleave(byte[] data, int ver, QrErrorCorrection ecl)
        {
            int numBlocks = NumErrorCorrectionBlocks[(int)ecl, ver];
            int blockEccLen = EccCodewordsPerBlock[(int)ecl, ver];
            int rawCodewords = NumRawDataModules(ver) / 8;
            int numShortBlocks = numBlocks - rawCodewords % numBlocks;
            int shortBlockLen = rawCodewords / numBlocks;

            var divisor = ReedSolomonDivisor(blockEccLen);
            var blocks = new List<byte[]>();
            for (int i = 0, k = 0; i < numBlocks; i++)
            {
                int datLen = shortBlockLen - blockEccLen + (i < numShortBlocks ? 0 : 1);
                var dat = new byte[datLen];
                Array.Copy(data, k, dat, 0, datLen);
                k += datLen;
                var ecc = ReedSolomonRemainder(dat, divisor);

                // Short blocks get a placeholder byte so all blocks line up while interleaving.
                var block = new byte[shortBlockLen + 1];
                Array.Copy(dat, block, datLen);
                Array.Copy(ecc, 0, block, block.Length - blockEccLen, blockEccLen);
                blocks.Add(block);
            }

            var result = new List<byte>(rawCodewords);
            for (int i = 0; i < blocks[0].Length; i++)
                for (int j = 0; j < blocks.Count; j++)
                    if (i != shortBlockLen - blockEccLen || j >= numShortBlocks)
                        result.Add(blocks[j][i]);
            return result.ToArray();
        }

        public static byte[] ReedSolomonDivisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = (byte)GfMultiply(result[j], root);
                    if (j + 1 < degree) result[j] ^= result[j + 1];
                }
                root = GfMultiply(root, 0x02);
            }
            return result;
        }

        public static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
        {
            var result = new byte[divisor.Length];
            foreach (var b in data)
            {
                int factor = b ^ result[0];
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int i = 0; i < result.Length; i++)
                    result[i] ^= (byte)GfMultiply(divisor[i], factor);
            }
            return result;
        }

        /// <summary>Multiplication in GF(2^8) modulo x^8 + x^4 + x^3 + x^2 + 1.</summary>
        public static int GfMultiply(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return z & 0xFF;
        }

        /// <summary>The 15 format bits (level + mask, BCH-protected and XOR-masked).</summary>
        public static int FormatInfo(QrErrorCorrection ecl, int mask)
        {
            int data = FormatBits[(int)ecl] << 3 | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            return ((data << 10) | rem) ^ 0x5412;
        }

        /// <summary>The 18 version bits (versions 7+).</summary>
        public static int VersionInfo(int version)
        {
            int rem = version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            return version << 12 | rem;
        }

        public static int[] AlignmentPatternPositions(int ver)
        {
            if (ver == 1) return new int[0];
            int size = ver * 4 + 17;
            int numAlign = ver / 7 + 2;
            int step = (ver * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
            var result = new int[numAlign];
            result[0] = 6;
            for (int i = numAlign - 1, pos = size - 7; i >= 1; i--, pos -= step) result[i] = pos;
            return result;
        }

        private static bool Bit(int x, int i) => ((x >> i) & 1) != 0;

        private sealed class Builder
        {
            private readonly int _version;
            private readonly int _size;
            private readonly QrErrorCorrection _ecl;
            private readonly bool[,] _modules;
            private readonly bool[,] _isFunction;

            public Builder(int version, QrErrorCorrection ecl)
            {
                _version = version;
                _ecl = ecl;
                _size = version * 4 + 17;
                _modules = new bool[_size, _size];
                _isFunction = new bool[_size, _size];
            }

            public bool[,] Build(byte[] codewords)
            {
                DrawFunctionPatterns();
                DrawCodewords(codewords);

                // Try every mask and keep the one with the lowest penalty.
                int bestMask = 0, bestPenalty = int.MaxValue;
                for (int mask = 0; mask < 8; mask++)
                {
                    ApplyMask(mask);
                    DrawFormatBits(mask);
                    int penalty = Penalty();
                    if (penalty < bestPenalty) { bestPenalty = penalty; bestMask = mask; }
                    ApplyMask(mask);   // XOR again to undo
                }
                ApplyMask(bestMask);
                DrawFormatBits(bestMask);
                return _modules;
            }

            private void Set(int x, int y, bool dark)
            {
                _modules[y, x] = dark;
                _isFunction[y, x] = true;
            }

            private void DrawFunctionPatterns()
            {
                for (int i = 0; i < _size; i++)
                {
                    Set(6, i, i % 2 == 0);
                    Set(i, 6, i % 2 == 0);
                }

                DrawFinder(3, 3);
                DrawFinder(_size - 4, 3);
                DrawFinder(3, _size - 4);

                var pos = AlignmentPatternPositions(_version);
                int n = pos.Length;
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                        if (!(i == 0 && j == 0 || i == 0 && j == n - 1 || i == n - 1 && j == 0))
                            DrawAlignment(pos[i], pos[j]);

                DrawFormatBits(0);   // reserve the area; redrawn once the mask is known
                DrawVersion();
            }

            private void DrawFinder(int x, int y)
            {
                for (int dy = -4; dy <= 4; dy++)
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        int xx = x + dx, yy = y + dy;
                        if (xx >= 0 && xx < _size && yy >= 0 && yy < _size)
                            Set(xx, yy, dist != 2 && dist != 4);
                    }
            }

            private void DrawAlignment(int x, int y)
            {
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }

            private void DrawFormatBits(int mask)
            {
                int bits = FormatInfo(_ecl, mask);

                for (int i = 0; i <= 5; i++) Set(8, i, Bit(bits, i));
                Set(8, 7, Bit(bits, 6));
                Set(8, 8, Bit(bits, 7));
                Set(7, 8, Bit(bits, 8));
                for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(bits, i));

                for (int i = 0; i < 8; i++) Set(_size - 1 - i, 8, Bit(bits, i));
                for (int i = 8; i < 15; i++) Set(8, _size - 15 + i, Bit(bits, i));
                Set(8, _size - 8, true);   // always-dark module
            }

            private void DrawVersion()
            {
                if (_version < 7) return;
                int bits = VersionInfo(_version);
                for (int i = 0; i < 18; i++)
                {
                    bool bit = Bit(bits, i);
                    int a = _size - 11 + i % 3, b = i / 3;
                    Set(a, b, bit);
                    Set(b, a, bit);
                }
            }

            private void DrawCodewords(byte[] data)
            {
                int i = 0;
                for (int right = _size - 1; right >= 1; right -= 2)
                {
                    if (right == 6) right = 5;   // skip the vertical timing column
                    for (int vert = 0; vert < _size; vert++)
                    {
                        for (int j = 0; j < 2; j++)
                        {
                            int x = right - j;
                            bool upward = ((right + 1) & 2) == 0;
                            int y = upward ? _size - 1 - vert : vert;
                            if (!_isFunction[y, x] && i < data.Length * 8)
                            {
                                _modules[y, x] = Bit(data[i >> 3], 7 - (i & 7));
                                i++;
                            }
                        }
                    }
                }
            }

            private void ApplyMask(int mask)
            {
                for (int y = 0; y < _size; y++)
                    for (int x = 0; x < _size; x++)
                    {
                        if (_isFunction[y, x]) continue;
                        bool invert;
                        switch (mask)
                        {
                            case 0: invert = (x + y) % 2 == 0; break;
                            case 1: invert = y % 2 == 0; break;
                            case 2: invert = x % 3 == 0; break;
                            case 3: invert = (x + y) % 3 == 0; break;
                            case 4: invert = (x / 3 + y / 2) % 2 == 0; break;
                            case 5: invert = x * y % 2 + x * y % 3 == 0; break;
                            case 6: invert = (x * y % 2 + x * y % 3) % 2 == 0; break;
                            default: invert = ((x + y) % 2 + x * y % 3) % 2 == 0; break;
                        }
                        if (invert) _modules[y, x] = !_modules[y, x];
                    }
            }

            /// <summary>The four ISO penalty rules: runs, 2×2 blocks, finder look-alikes, dark balance.</summary>
            private int Penalty()
            {
                int result = 0;

                for (int pass = 0; pass < 2; pass++)
                {
                    for (int a = 0; a < _size; a++)
                    {
                        int run = 0;
                        bool prev = false;
                        for (int b = 0; b < _size; b++)
                        {
                            bool m = pass == 0 ? _modules[a, b] : _modules[b, a];
                            if (b > 0 && m == prev) run++;
                            else
                            {
                                if (run >= 5) result += run - 2;
                                run = 1;
                                prev = m;
                            }
                        }
                        if (run >= 5) result += run - 2;

                        // 1:1:3:1:1 finder-like patterns with 4 light modules on one side.
                        for (int b = 0; b + 11 <= _size; b++)
                        {
                            if (MatchesFinderLike(pass, a, b, false) || MatchesFinderLike(pass, a, b, true))
                                result += 40;
                        }
                    }
                }

                for (int y = 0; y < _size - 1; y++)
                    for (int x = 0; x < _size - 1; x++)
                    {
                        bool c = _modules[y, x];
                        if (c == _modules[y, x + 1] && c == _modules[y + 1, x] && c == _modules[y + 1, x + 1])
                            result += 3;
                    }

                int dark = 0;
                foreach (var m in _modules) if (m) dark++;
                int total = _size * _size;
                int k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
                result += Math.Max(0, k) * 10;
                return result;
            }

            private static readonly bool[] FinderLike = { true, false, true, true, true, false, true, false, false, false, false };

            private bool MatchesFinderLike(int pass, int a, int start, bool reversed)
            {
                for (int i = 0; i < 11; i++)
                {
                    int b = start + i;
                    bool m = pass == 0 ? _modules[a, b] : _modules[b, a];
                    bool want = reversed ? FinderLike[10 - i] : FinderLike[i];
                    if (m != want) return false;
                }
                return true;
            }
        }
    }
}
