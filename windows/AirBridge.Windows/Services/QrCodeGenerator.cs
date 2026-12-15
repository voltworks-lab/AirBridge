using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AirBridge.Windows.Services;

/// <summary>
/// Pure C# ISO-18004 QR Code encoder (Byte mode, ECC Level M, Versions 1-10) with zero external dependencies.
/// </summary>
public static class QrCodeGenerator
{
    private readonly record struct VersionSpec(
        int Version,
        int TotalCodewords,
        int EcPerBlock,
        int Group1Blocks,
        int Group1Data,
        int Group2Blocks,
        int Group2Data,
        int[] AlignmentCenters)
    {
        public int TotalDataCodewords => (Group1Blocks * Group1Data) + (Group2Blocks * Group2Data);
    }

    private static readonly VersionSpec[] Specs =
    [
        new(1, 26, 10, 1, 16, 0, 0, []),
        new(2, 44, 16, 1, 28, 0, 0, [6, 18]),
        new(3, 70, 26, 1, 44, 0, 0, [6, 22]),
        new(4, 100, 18, 2, 32, 0, 0, [6, 26]),
        new(5, 134, 24, 2, 43, 0, 0, [6, 30]),
        new(6, 172, 16, 4, 27, 0, 0, [6, 34]),
        new(7, 196, 18, 4, 31, 0, 0, [6, 22, 38]),
        new(8, 242, 22, 2, 38, 2, 39, [6, 24, 42]),
        new(9, 292, 22, 3, 36, 2, 37, [6, 26, 46]),
        new(10, 346, 26, 4, 43, 1, 44, [6, 28, 50]),
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeGenerator()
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

    public static bool[,] Encode(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        VersionSpec spec = SelectVersion(payload.Length);

        var bits = new List<bool>(spec.TotalDataCodewords * 8);
        // Mode indicator: 0100 (Byte)
        AppendBits(bits, 0b0100, 4);
        int countBitLength = spec.Version <= 9 ? 8 : 16;
        AppendBits(bits, payload.Length, countBitLength);
        foreach (byte b in payload)
        {
            AppendBits(bits, b, 8);
        }

        int dataCapacityBits = spec.TotalDataCodewords * 8;
        int terminator = Math.Min(4, dataCapacityBits - bits.Count);
        AppendBits(bits, 0, terminator);
        while (bits.Count % 8 != 0)
        {
            bits.Add(false);
        }

        byte[] dataBytes = new byte[spec.TotalDataCodewords];
        int byteIndex = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++)
            {
                val = (byte)((val << 1) | (bits[i + b] ? 1 : 0));
            }
            dataBytes[byteIndex++] = val;
        }

        bool padToggle = true;
        while (byteIndex < dataBytes.Length)
        {
            dataBytes[byteIndex++] = padToggle ? (byte)0xEC : (byte)0x11;
            padToggle = !padToggle;
        }

        byte[] allCodewords = InterleaveDataAndEc(dataBytes, spec);

        int size = spec.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec);
        DrawCodewords(modules, isFunction, allCodewords);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,]? bestMatrix = null;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, mask);
            DrawFormatBits(candidate, mask); // EC Level M = 0b00
            if (spec.Version >= 7)
            {
                DrawVersionBits(candidate, spec.Version);
            }

            int penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestMatrix = candidate;
            }
        }

        return bestMatrix!;
    }

    public static BitmapSource RenderBitmap(string text, int pixelsPerModule = 6, int quietZoneModules = 3)
    {
        bool[,] matrix = Encode(text);
        int moduleSize = matrix.GetLength(0);
        int totalModules = moduleSize + (quietZoneModules * 2);
        int pxSize = totalModules * pixelsPerModule;
        int stride = pxSize * 4;
        byte[] pixels = new byte[pxSize * stride];

        // Fill white background (BGRA: 255,255,255,255)
        Array.Fill(pixels, (byte)255);

        for (int my = 0; my < moduleSize; my++)
        {
            for (int mx = 0; mx < moduleSize; mx++)
            {
                if (!matrix[my, mx])
                {
                    continue;
                }

                int startY = (my + quietZoneModules) * pixelsPerModule;
                int startX = (mx + quietZoneModules) * pixelsPerModule;

                for (int dy = 0; dy < pixelsPerModule; dy++)
                {
                    int rowOffset = (startY + dy) * stride;
                    for (int dx = 0; dx < pixelsPerModule; dx++)
                    {
                        int idx = rowOffset + ((startX + dx) * 4);
                        pixels[idx] = 15;     // B
                        pixels[idx + 1] = 23; // G
                        pixels[idx + 2] = 42; // R (#0F172A dark slate modules)
                        pixels[idx + 3] = 255;
                    }
                }
            }
        }

        var bitmap = BitmapSource.Create(
            pxSize,
            pxSize,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static VersionSpec SelectVersion(int byteCount)
    {
        foreach (var spec in Specs)
        {
            int headerBits = 4 + (spec.Version <= 9 ? 8 : 16);
            int maxBytes = ((spec.TotalDataCodewords * 8) - headerBits) / 8;
            if (byteCount <= maxBytes)
            {
                return spec;
            }
        }
        throw new ArgumentException($"QR payload too long ({byteCount} bytes; max supported is 213 bytes).");
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (int i = length - 1; i >= 0; i--)
        {
            bits.Add(((value >> i) & 1) != 0);
        }
    }

    private static byte[] InterleaveDataAndEc(byte[] data, VersionSpec spec)
    {
        int totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        byte[] gen = ReedSolomonGenerator(spec.EcPerBlock);

        int offset = 0;
        for (int i = 0; i < totalBlocks; i++)
        {
            int len = i < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data;
            var block = new byte[len];
            Array.Copy(data, offset, block, 0, len);
            offset += len;
            dataBlocks[i] = block;
            ecBlocks[i] = ReedSolomonRemainder(block, gen, spec.EcPerBlock);
        }

        var result = new List<byte>(spec.TotalCodewords);
        int maxDataLen = Math.Max(spec.Group1Data, spec.Group2Data);
        for (int col = 0; col < maxDataLen; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                if (col < dataBlocks[b].Length)
                {
                    result.Add(dataBlocks[b][col]);
                }
            }
        }

        for (int col = 0; col < spec.EcPerBlock; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                result.Add(ecBlocks[b][col]);
            }
        }

        return result.ToArray();
    }

    private static byte GfMul(byte a, byte b)
    {
        if (a == 0 || b == 0) return 0;
        return GfExp[GfLog[a] + GfLog[b]];
    }

    private static byte[] ReedSolomonGenerator(int degree)
    {
        byte[] poly = [1];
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

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] generator, int ecCount)
    {
        byte[] rem = new byte[ecCount];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecCount - 1);
            rem[ecCount - 1] = 0;
            for (int i = 0; i < ecCount; i++)
            {
                rem[i] ^= GfMul(generator[i + 1], factor);
            }
        }
        return rem;
    }

    private static void DrawFunctionPatterns(bool[,] m, bool[,] f, VersionSpec spec)
    {
        int size = m.GetLength(0);

        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunctionModule(m, f, 6, i, i % 2 == 0);
            SetFunctionModule(m, f, i, 6, i % 2 == 0);
        }

        // Finder patterns + separators
        DrawFinderPattern(m, f, 3, 3);
        DrawFinderPattern(m, f, size - 4, 3);
        DrawFinderPattern(m, f, 3, size - 4);

        // Alignment patterns
        int[] centers = spec.AlignmentCenters;
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                bool isCorner = (i == 0 && j == 0) ||
                                (i == 0 && j == centers.Length - 1) ||
                                (i == centers.Length - 1 && j == 0);
                if (!isCorner)
                {
                    DrawAlignmentPattern(m, f, centers[i], centers[j]);
                }
            }
        }

        // Format info reservation + dark module
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                f[8, i] = true;
                f[i, 8] = true;
            }
        }
        for (int i = size - 8; i < size; i++)
        {
            f[8, i] = true;
            f[i, 8] = true;
        }
        SetFunctionModule(m, f, 8, size - 8, true);

        // Version info reservation (V >= 7)
        if (spec.Version >= 7)
        {
            for (int i = 0; i < 6; i++)
            {
                for (int j = 0; j < 3; j++)
                {
                    f[size - 11 + j, i] = true;
                    f[i, size - 11 + j] = true;
                }
            }
        }
    }

    private static void DrawFinderPattern(bool[,] m, bool[,] f, int cx, int cy)
    {
        int size = m.GetLength(0);
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx;
                int y = cy + dy;
                if (x < 0 || y < 0 || x >= size || y >= size) continue;
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                bool dark = dist != 2 && dist != 4;
                SetFunctionModule(m, f, x, y, dark);
            }
        }
    }

    private static void DrawAlignmentPattern(bool[,] m, bool[,] f, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunctionModule(m, f, cx + dx, cy + dy, dist != 1);
            }
        }
    }

    private static void SetFunctionModule(bool[,] m, bool[,] f, int x, int y, bool dark)
    {
        m[y, x] = dark;
        f[y, x] = true;
    }

    private static void DrawCodewords(bool[,] m, bool[,] f, byte[] data)
    {
        int size = m.GetLength(0);
        int bitIdx = 0;
        int totalBits = data.Length * 8;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (!f[y, x] && bitIdx < totalBits)
                    {
                        bool bit = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        m[y, x] = bit;
                        bitIdx++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] m, bool[,] f, int mask)
    {
        int size = m.GetLength(0);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (f[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => false
                };
                if (invert)
                {
                    m[y, x] = !m[y, x];
                }
            }
        }
    }

    private static void DrawFormatBits(bool[,] m, int mask)
    {
        // ECC Level M = 00 -> 5-bit data = (0b00 << 3) | mask
        int data = mask & 0x7;
        int rem = data;
        for (int i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        }
        int bits = ((data << 10) | rem) ^ 0x5412;

        int size = m.GetLength(0);
        // Copy 1 around top-left finder: m[y, x]
        for (int i = 0; i <= 5; i++)
        {
            m[i, 8] = GetBit(bits, i);
        }
        m[7, 8] = GetBit(bits, 6);
        m[8, 8] = GetBit(bits, 7);
        m[8, 7] = GetBit(bits, 8);
        for (int i = 9; i < 15; i++)
        {
            m[8, 14 - i] = GetBit(bits, i);
        }

        // Copy 2 around top-right and bottom-left finders: m[y, x]
        for (int i = 0; i < 8; i++)
        {
            m[8, size - 1 - i] = GetBit(bits, i);
        }
        for (int i = 8; i < 15; i++)
        {
            m[size - 15 + i, 8] = GetBit(bits, i);
        }
        m[size - 8, 8] = true;
    }

    private static void DrawVersionBits(bool[,] m, int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
        {
            rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
        }
        int bits = (version << 12) | rem;
        int size = m.GetLength(0);

        for (int i = 0; i < 18; i++)
        {
            bool bit = GetBit(bits, i);
            int a = size - 11 + (i % 3);
            int b = i / 3;
            m[a, b] = bit;
            m[b, a] = bit;
        }
    }

    private static bool GetBit(int val, int idx) => ((val >> idx) & 1) != 0;

    private static int ComputePenalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;

        // Rule 1: 5+ consecutive same color in rows and cols
        for (int y = 0; y < size; y++)
        {
            int runRow = 1;
            int runCol = 1;
            for (int x = 1; x < size; x++)
            {
                if (m[y, x] == m[y, x - 1])
                {
                    runRow++;
                    if (runRow == 5) penalty += 3;
                    else if (runRow > 5) penalty++;
                }
                else
                {
                    runRow = 1;
                }

                if (m[x, y] == m[x - 1, y])
                {
                    runCol++;
                    if (runCol == 5) penalty += 3;
                    else if (runCol > 5) penalty++;
                }
                else
                {
                    runCol = 1;
                }
            }
        }

        // Rule 2: 2x2 blocks
        for (int y = 0; y < size - 1; y++)
        {
            for (int x = 0; x < size - 1; x++)
            {
                bool c = m[y, x];
                if (m[y, x + 1] == c && m[y + 1, x] == c && m[y + 1, x + 1] == c)
                {
                    penalty += 3;
                }
            }
        }

        return penalty;
    }
}
