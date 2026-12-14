using System;
using System.Collections.Generic;
using System.Text;

namespace StraznikPracowni
{
    /// <summary>
    /// Kod QR (tryb bajtowy, poziom korekcji M, wersje 1–10 – do ok. 200 bajtów), bez zewnętrznych bibliotek.
    /// Algorytm według normy ISO/IEC 18004 (w układzie znanym z generatora Nayuki).
    /// </summary>
    internal sealed class QrCode
    {
        public readonly int Size;
        private readonly bool[,] _modules;   // [y, x], true = ciemny
        private readonly bool[,] _function;  // moduły stałe (wzorce, format) – bez danych i maski

        public bool this[int x, int y] => _modules[y, x];

        // Poziom M, wersje 1–10 (indeks 0 nieużywany).
        private static readonly int[] EccPerBlock = { -1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
        private static readonly int[] Blocks = { -1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
        private const int EccFormatBits = 0; // M

        public static QrCode FromText(string text) => FromBytes(Encoding.UTF8.GetBytes(text));

        public static QrCode FromBytes(byte[] data)
        {
            for (int version = 1; version <= 10; version++)
            {
                int capacityBits = DataCodewords(version) * 8;
                int countBits = version <= 9 ? 8 : 16;
                if (4 + countBits + data.Length * 8 > capacityBits) continue;

                var bits = new List<bool>();
                Append(bits, 0x4, 4);
                Append(bits, data.Length, countBits);
                foreach (byte b in data) Append(bits, b, 8);
                Append(bits, 0, Math.Min(4, capacityBits - bits.Count));
                Append(bits, 0, (8 - bits.Count % 8) % 8);
                for (int pad = 0xEC; bits.Count < capacityBits; pad ^= 0xEC ^ 0x11) Append(bits, pad, 8);

                var codewords = new byte[bits.Count / 8];
                for (int i = 0; i < bits.Count; i++) if (bits[i]) codewords[i >> 3] |= (byte)(1 << (7 - (i & 7)));
                return new QrCode(version, codewords);
            }
            throw new ArgumentException("Tekst jest za długi na kod QR.");
        }

        private QrCode(int version, byte[] dataCodewords)
        {
            Size = version * 4 + 17;
            _modules = new bool[Size, Size];
            _function = new bool[Size, Size];

            DrawFunctionPatterns(version);
            DrawCodewords(AddEccAndInterleave(version, dataCodewords));

            // Maska z najmniejszą karą (czytelność dla aparatów).
            int best = 0, bestPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(mask);
                DrawFormatBits(mask);
                int penalty = Penalty();
                if (penalty < bestPenalty) { best = mask; bestPenalty = penalty; }
                ApplyMask(mask); // XOR – cofnięcie
            }
            ApplyMask(best);
            DrawFormatBits(best);
        }

        private static void Append(List<bool> bits, int value, int length)
        {
            for (int i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }

        private static int RawDataModules(int version)
        {
            int result = (16 * version + 128) * version + 64;
            if (version >= 2)
            {
                int numAlign = version / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (version >= 7) result -= 36;
            }
            return result;
        }

        private static int DataCodewords(int version) => RawDataModules(version) / 8 - EccPerBlock[version] * Blocks[version];

        // ---------- Wzorce stałe ----------

        private void SetFunction(int x, int y, bool dark)
        {
            _modules[y, x] = dark;
            _function[y, x] = true;
        }

        private void DrawFunctionPatterns(int version)
        {
            for (int i = 0; i < Size; i++)
            {
                SetFunction(6, i, i % 2 == 0);
                SetFunction(i, 6, i % 2 == 0);
            }
            DrawFinder(3, 3);
            DrawFinder(Size - 4, 3);
            DrawFinder(3, Size - 4);

            var align = AlignmentPositions(version);
            int n = align.Length;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    if (!(i == 0 && j == 0 || i == 0 && j == n - 1 || i == n - 1 && j == 0))
                        for (int dy = -2; dy <= 2; dy++)
                            for (int dx = -2; dx <= 2; dx++)
                                SetFunction(align[i] + dx, align[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);

            DrawFormatBits(0); // rezerwacja miejsca
            if (version >= 7)
            {
                int rem = version;
                for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
                long bits = (long)version << 12 | (uint)rem;
                for (int i = 0; i < 18; i++)
                {
                    bool bit = ((bits >> i) & 1) != 0;
                    int a = Size - 11 + i % 3, b = i / 3;
                    SetFunction(a, b, bit);
                    SetFunction(b, a, bit);
                }
            }
        }

        private void DrawFinder(int x, int y)
        {
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    int xx = x + dx, yy = y + dy;
                    if (xx >= 0 && xx < Size && yy >= 0 && yy < Size) SetFunction(xx, yy, dist != 2 && dist != 4);
                }
        }

        private int[] AlignmentPositions(int version)
        {
            if (version == 1) return new int[0];
            int numAlign = version / 7 + 2;
            int step = (version * 8 + numAlign * 3 + 5) / (numAlign * 4 - 4) * 2;
            var result = new int[numAlign];
            result[0] = 6;
            for (int i = numAlign - 1, pos = Size - 7; i >= 1; i--, pos -= step) result[i] = pos;
            return result;
        }

        private void DrawFormatBits(int mask)
        {
            int data = EccFormatBits << 3 | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = (data << 10 | rem) ^ 0x5412;
            bool Bit(int i) => ((bits >> i) & 1) != 0;

            for (int i = 0; i <= 5; i++) SetFunction(8, i, Bit(i));
            SetFunction(8, 7, Bit(6));
            SetFunction(8, 8, Bit(7));
            SetFunction(7, 8, Bit(8));
            for (int i = 9; i < 15; i++) SetFunction(14 - i, 8, Bit(i));

            for (int i = 0; i < 8; i++) SetFunction(Size - 1 - i, 8, Bit(i));
            for (int i = 8; i < 15; i++) SetFunction(8, Size - 15 + i, Bit(i));
            SetFunction(8, Size - 8, true);
        }

        // ---------- Dane i korekcja błędów (Reed–Solomon) ----------

        private static byte[] AddEccAndInterleave(int version, byte[] data)
        {
            int numBlocks = Blocks[version], eccLen = EccPerBlock[version];
            int rawCodewords = RawDataModules(version) / 8;
            int numShort = numBlocks - rawCodewords % numBlocks;
            int shortLen = rawCodewords / numBlocks;

            var divisor = RsDivisor(eccLen);
            var blocks = new List<byte[]>();
            for (int i = 0, k = 0; i < numBlocks; i++)
            {
                int len = shortLen - eccLen + (i < numShort ? 0 : 1);
                var dat = new byte[len];
                Array.Copy(data, k, dat, 0, len);
                k += len;
                var ecc = RsRemainder(dat, divisor);
                var block = new byte[shortLen + 1];
                Array.Copy(dat, block, len);
                // krótkie bloki mają „dziurę” na pozycji shortLen - eccLen (pomijaną przy przeplocie)
                Array.Copy(ecc, 0, block, shortLen + 1 - eccLen, eccLen);
                blocks.Add(block);
            }

            var result = new List<byte>(rawCodewords);
            for (int i = 0; i < shortLen + 1; i++)
                for (int j = 0; j < blocks.Count; j++)
                    if (i != shortLen - eccLen || j >= numShort) result.Add(blocks[j][i]);
            return result.ToArray();
        }

        private static byte[] RsDivisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = Mul(result[j], root);
                    if (j + 1 < degree) result[j] ^= result[j + 1];
                }
                root = Mul(root, 0x02);
            }
            return result;
        }

        private static byte[] RsRemainder(byte[] data, byte[] divisor)
        {
            var result = new byte[divisor.Length];
            foreach (byte b in data)
            {
                int factor = b ^ result[0];
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int i = 0; i < result.Length; i++) result[i] ^= Mul(divisor[i], factor);
            }
            return result;
        }

        private static byte Mul(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private void DrawCodewords(byte[] data)
        {
            int i = 0;
            for (int right = Size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < Size; vert++)
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? Size - 1 - vert : vert;
                        if (!_function[y, x] && i < data.Length * 8)
                        {
                            _modules[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                            i++;
                        }
                    }
            }
        }

        private void ApplyMask(int mask)
        {
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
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
                    if (!_function[y, x] && invert) _modules[y, x] = !_modules[y, x];
                }
        }

        /// <summary>Uproszczona kara normy: serie, bloki 2×2, wzorce podobne do znaczników, proporcja ciemnych.</summary>
        private int Penalty()
        {
            int result = 0, dark = 0;
            for (int pass = 0; pass < 2; pass++)
                for (int a = 0; a < Size; a++)
                {
                    int run = 1;
                    for (int b = 1; b < Size; b++)
                    {
                        bool prev = pass == 0 ? _modules[a, b - 1] : _modules[b - 1, a];
                        bool cur = pass == 0 ? _modules[a, b] : _modules[b, a];
                        if (cur == prev) { run++; if (run == 5) result += 3; else if (run > 5) result++; }
                        else run = 1;
                    }
                    for (int b = 0; b + 6 < Size; b++)
                    {
                        bool M(int k) => pass == 0 ? _modules[a, b + k] : _modules[b + k, a];
                        if (M(0) && !M(1) && M(2) && M(3) && M(4) && !M(5) && M(6)) result += 40;
                    }
                }
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    if (_modules[y, x]) dark++;
                    if (x + 1 < Size && y + 1 < Size && _modules[y, x] == _modules[y, x + 1]
                        && _modules[y, x] == _modules[y + 1, x] && _modules[y, x] == _modules[y + 1, x + 1]) result += 3;
                }
            int total = Size * Size;
            int k2 = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
            return result + Math.Max(0, k2) * 10;
        }
    }
}
