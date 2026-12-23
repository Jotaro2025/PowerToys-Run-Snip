// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Zero-dependency, <see cref="ArrayPool{T}"/>-backed QR Code (Model 2, V1–V10)
/// and 1D Code-128B scanner operating directly on BGRA32 pixel spans.
/// </summary>
internal static partial class QrAndBarcodeScanner
{
    internal sealed record ScanResult(string Format, string Text, Uri? HttpUri);

    private static readonly char[] AlphanumericTable =
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:".ToCharArray();

    // Total data codewords for QR Version 1..10 and EC level index (0=M, 1=L, 2=H, 3=Q).
    private static readonly int[,] DataCodewordTable =
    {
        { 16, 19, 9, 13 },     // V1
        { 28, 34, 16, 22 },    // V2
        { 44, 55, 26, 34 },    // V3
        { 64, 80, 36, 48 },    // V4
        { 86, 108, 46, 62 },   // V5
        { 108, 136, 60, 76 },  // V6
        { 124, 156, 66, 88 },  // V7
        { 154, 194, 86, 110 }, // V8
        { 182, 232, 100, 132 }, // V9
        { 216, 274, 122, 154 }, // V10
    };

    /// <summary>Scans a bitmap and stops promptly when the owner window closes.</summary>
    public static IReadOnlyList<ScanResult> Scan(BitmapSource bitmap, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bitmap == null || bitmap.PixelWidth < 21 || bitmap.PixelHeight < 8)
        {
            return Array.Empty<ScanResult>();
        }

        BitmapSource src = bitmap.Format == PixelFormats.Bgra32 || bitmap.Format == PixelFormats.Pbgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);

        int w = src.PixelWidth;
        int h = src.PixelHeight;
        int stride = w * 4;
        int byteLen = stride * h;
        byte[] rented = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            src.CopyPixels(rented, stride, 0);
            return ScanBgra(rented.AsSpan(0, byteLen), w, h, stride, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Scans a raw BGRA32 pixel buffer for QR codes and 1D Code-128B barcodes.
    /// </summary>
    public static IReadOnlyList<ScanResult> ScanBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
        => ScanBgra(bgra, width, height, stride, CancellationToken.None);

    /// <summary>Scans BGRA pixels with cancellation checks between expensive regions.</summary>
    public static IReadOnlyList<ScanResult> ScanBgra(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int stride,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bgra.IsEmpty || width < 21 || height < 8 || stride < width * 4 || bgra.Length < stride * height)
        {
            return Array.Empty<ScanResult>();
        }

        int pixelCount = width * height;
        byte[] binary = ArrayPool<byte>.Shared.Rent(pixelCount);
        try
        {
            var bin = binary.AsSpan(0, pixelCount);
            BinarizeBgra(bgra, width, height, stride, bin, cancellationToken);
            var results = new List<ScanResult>(2);

            // Multi-code collection: first try the whole image; if that fails
            // (or to find more codes), scan tile subdivisions so side-by-side
            // codes — which break the single-bbox module-size estimate — are
            // still decoded individually. Bounded and deduplicated.
            if (width >= 21 && height >= 21)
            {
                TryCollectQrCodes(bin, width, height, results, maxCodes: MaxCodesPerScan, cancellationToken);
            }

            // 1D barcodes: scan several horizontal bands so stacked or stacked-
            // layout barcodes are all found, not just the one crossing the midline.
            if (TryDecodeCode128FromBinary(bin, width, height, out string? barcodeText, cancellationToken)
                && !string.IsNullOrEmpty(barcodeText)
                && !results.Any(r => r.Format == "CODE-128" && r.Text == barcodeText))
            {
                TryNormalizeHttpUrl(barcodeText, out Uri? uri);
                results.Add(new ScanResult("CODE-128", barcodeText, uri));
            }

            return results;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(binary);
        }
    }

    /// <summary>Upper bound on codes collected from one image.</summary>
    private const int MaxCodesPerScan = 8;

    internal readonly record struct RectInt(int X, int Y, int Width, int Height);

    /// <summary>
    /// Work budget for QR subdivision scanning. Without a code, the old
    /// recursive split visited 85 regions totalling ~15× the image area
    /// (each level's four half-size children sum to 2×), competing with the
    /// concurrent OCR for CPU. Breadth-first order plus this budget bounds
    /// the scanned area to ~8× the image (whole + halves + quarters plus
    /// seam overlap, which
    /// covers side-by-side and 2×2 layouts), keeps depth 3 for small images
    /// via the area floor, and stops subdividing after a time cap. The first
    /// (whole-image) scan always runs.
    /// </summary>
    internal sealed class QrScanBudget
    {
        internal const int MaxDepth = 3;
        internal const long MinScannedAreaBudget = 4_000_000;
        internal const long ScannedAreaMultiple = 8;
        internal const long MaxElapsedMs = 1500;

        private readonly long _areaBudget;
        private long _scannedArea;

        public QrScanBudget(long imageArea)
        {
            _areaBudget = Math.Max(MinScannedAreaBudget, imageArea * ScannedAreaMultiple);
        }

        /// <summary>
        /// Charges one region scan of <paramref name="area"/> pixels at
        /// <paramref name="depth"/>; false when depth, area or elapsed-time
        /// budget is exhausted (the first scan is always allowed).
        /// </summary>
        internal bool TryConsume(long area, int depth, long elapsedMs)
        {
            if (depth > MaxDepth)
            {
                return false;
            }

            if (_scannedArea > 0
                && (elapsedMs > MaxElapsedMs || _scannedArea + area > _areaBudget))
            {
                return false;
            }

            _scannedArea += area;
            return true;
        }
    }

    /// <summary>
    /// Decodes QR codes by trying the whole image, then breadth-first half
    /// splits while codes remain and the scan budget lasts. Whole-image
    /// decoding covers the common single-code case at full accuracy; splits
    /// rescue side-by-side/stacked layouts where one merged bbox breaks the
    /// finder-pattern estimate. Regions are views into the shared binary
    /// (origin + stride), so no per-region scratch copy is made.
    /// </summary>
    private static void TryCollectQrCodes(
        Span<byte> bin,
        int width,
        int height,
        List<ScanResult> results,
        int maxCodes,
        CancellationToken cancellationToken)
    {
        var budget = new QrScanBudget((long)width * height);
        long startTimestamp = Stopwatch.GetTimestamp();
        var queue = new List<(RectInt Rect, int Depth)>
        {
            (new RectInt(0, 0, width, height), 0),
        };

        for (int head = 0; head < queue.Count && results.Count < maxCodes; head++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (rect, depth) = queue[head];
            long elapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            if (!budget.TryConsume((long)rect.Width * rect.Height, depth, elapsedMs))
            {
                continue;
            }

            bool decoded = TryDecodeQrFromBinary(
                bin,
                width,
                rect,
                out string? text,
                out RectInt box,
                cancellationToken);
            if (decoded
                && !string.IsNullOrEmpty(text)
                && !results.Any(r => r.Format == "QR" && r.Text == text))
            {
                TryNormalizeHttpUrl(text, out Uri? uri);
                results.Add(new ScanResult("QR", text, uri));
            }

            // No dark extent worth splitting (blank/sparse region): children
            // cannot contain a code either. This prunes most of the tree on
            // no-code images with large blank areas.
            if (results.Count >= maxCodes || depth >= QrScanBudget.MaxDepth
                || box.Width <= 14 || box.Height <= 14)
            {
                continue;
            }

            // Split candidates: prefer the full-height halves (side-by-side codes are
            // the common layout — a vertical cut keeps each code intact), then the
            // full-width halves for stacked codes. A small overlap keeps codes on
            // the seam inside one tile.
            int o = 4;
            int halfW = rect.Width / 2;
            int halfH = rect.Height / 2;
            if (halfW < 21 && halfH < 21)
            {
                continue;
            }

            (int X, int Y, int W, int H)[] quads = halfW >= 21
                ? new (int, int, int, int)[4]
                {
                    (0, 0, halfW + o, rect.Height),
                    (halfW - o, 0, rect.Width - halfW + o, rect.Height),
                    (0, 0, rect.Width, halfH + o),
                    (0, halfH - o, rect.Width, rect.Height - halfH + o),
                }
                : new (int, int, int, int)[2]
                {
                    (0, 0, rect.Width, halfH + o),
                    (0, halfH - o, rect.Width, rect.Height - halfH + o),
                };
            foreach (var (qx, qy, qw, qh) in quads)
            {
                if (qw < 21 || qh < 21 || qx < 0 || qy < 0
                    || qx + qw > rect.Width || qy + qh > rect.Height)
                {
                    continue;
                }

                queue.Add((new RectInt(rect.X + qx, rect.Y + qy, qw, qh), depth + 1));
            }
        }
    }

    /// <summary>
    /// Checks whether <paramref name="text"/> is a valid <c>http://</c> or <c>https://</c> URL.
    /// </summary>
    public static bool TryNormalizeHttpUrl(string text, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed)
            && (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Renders a clean Version 1 or Version 2 QR Code (Byte mode, Mask 0, EC Level L) into a BGRA32 buffer.
    /// Used by unit tests and synthetic verification.
    /// </summary>
    internal static byte[] RenderQrBgra(string payload, int modulePixels, int quietZoneModules, out int width, out int height, out int stride)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(payload ?? string.Empty);
        int version = utf8.Length <= 17 ? 1 : 2;
        int dim = 17 + (4 * version);
        bool[,] isFunc = new bool[dim, dim];
        bool[,] modules = new bool[dim, dim];

        PlaceFinderPattern(modules, isFunc, 0, 0, dim);
        PlaceFinderPattern(modules, isFunc, dim - 7, 0, dim);
        PlaceFinderPattern(modules, isFunc, 0, dim - 7, dim);

        for (int i = 8; i < dim - 8; i++)
        {
            isFunc[6, i] = true;
            modules[6, i] = (i & 1) == 0;
            isFunc[i, 6] = true;
            modules[i, 6] = (i & 1) == 0;
        }

        if (version == 2)
        {
            int ax = dim - 7;
            int ay = dim - 7;
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    isFunc[ay + dy, ax + dx] = true;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    modules[ay + dy, ax + dx] = dist != 1;
                }
            }
        }

        // Reserve format info & dark module.
        for (int i = 0; i < 9; i++)
        {
            if (i < dim)
            {
                isFunc[8, i] = true;
                isFunc[i, 8] = true;
            }
        }

        for (int i = 0; i < 8; i++)
        {
            isFunc[8, dim - 1 - i] = true;
            isFunc[dim - 1 - i, 8] = true;
        }

        isFunc[dim - 8, 8] = true;
        modules[dim - 8, 8] = true;

        // Write Format Info for EC Level L (01), Mask 0 (000) -> data bits 01000 (8), XOR 0x5412.
        int formatBits = (0b01_000 << 10) ^ 0x5412;
        WriteFormatBits(modules, dim, formatBits);

        // Encode byte-mode bitstream into data codewords.
        int totalCodewords = version == 1 ? 26 : 44;
        byte[] codewords = new byte[totalCodewords];
        int bitPos = 0;
        WriteBits(codewords, ref bitPos, 0b0100, 4);
        WriteBits(codewords, ref bitPos, utf8.Length, 8);
        for (int i = 0; i < utf8.Length; i++)
        {
            WriteBits(codewords, ref bitPos, utf8[i], 8);
        }

        WriteBits(codewords, ref bitPos, 0, Math.Min(4, (totalCodewords * 8) - bitPos));
        while ((bitPos & 7) != 0)
        {
            WriteBits(codewords, ref bitPos, 0, 1);
        }

        byte pad = 0xEC;
        while (bitPos < totalCodewords * 8)
        {
            WriteBits(codewords, ref bitPos, pad, 8);
            pad = pad == 0xEC ? (byte)0x11 : (byte)0xEC;
        }

        // Place data bits in zig-zag order with Mask 0: ((r + c) & 1) == 0.
        int cwBitIdx = 0;
        bool upward = true;
        for (int right = dim - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (int v = 0; v < dim; v++)
            {
                int r = upward ? (dim - 1 - v) : v;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (isFunc[r, c])
                    {
                        continue;
                    }

                    bool bit = false;
                    if (cwBitIdx < totalCodewords * 8)
                    {
                        bit = ((codewords[cwBitIdx >> 3] >> (7 - (cwBitIdx & 7))) & 1) != 0;
                        cwBitIdx++;
                    }

                    if (((r + c) & 1) == 0)
                    {
                        bit = !bit;
                    }

                    modules[r, c] = bit;
                }
            }

            upward = !upward;
        }

        int totalModules = dim + (2 * quietZoneModules);
        width = totalModules * modulePixels;
        height = totalModules * modulePixels;
        stride = width * 4;
        byte[] bgra = new byte[stride * height];
        bgra.AsSpan().Fill(255); // White background

        for (int mr = 0; mr < dim; mr++)
        {
            for (int mc = 0; mc < dim; mc++)
            {
                if (!modules[mr, mc])
                {
                    continue;
                }

                int py0 = (mr + quietZoneModules) * modulePixels;
                int px0 = (mc + quietZoneModules) * modulePixels;
                for (int dy = 0; dy < modulePixels; dy++)
                {
                    int rowOff = (py0 + dy) * stride;
                    for (int dx = 0; dx < modulePixels; dx++)
                    {
                        int off = rowOff + ((px0 + dx) * 4);
                        bgra[off + 0] = 0;
                        bgra[off + 1] = 0;
                        bgra[off + 2] = 0;
                        bgra[off + 3] = 255;
                    }
                }
            }
        }

        return bgra;
    }

    private static void BinarizeBgra(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int stride,
        Span<byte> binary,
        CancellationToken cancellationToken)
    {
        // Single luminance pass: stash luma into `binary` while summing; the
        // threshold pass then reads bytes instead of recomputing 3-channel luma.
        long sum = 0;
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = bgra.Slice(y * stride, width * 4);
            var bRow = binary.Slice(y * width, width);
            for (int x = 0; x < width; x++)
            {
                int i = x * 4;
                byte lum = (byte)(((row[i + 2] * 77) + (row[i + 1] * 150) + (row[i] * 29)) >> 8);
                bRow[x] = lum;
                sum += lum;
            }
        }

        int threshold = (int)(sum / Math.Max(1, (long)width * height));
        threshold = Math.Clamp(threshold, 32, 224);

        if (Vector.IsHardwareAccelerated && binary.Length >= Vector<byte>.Count)
        {
            var threshVec = new Vector<byte>((byte)threshold);
            var one = Vector<byte>.One;
            int vecEnd = binary.Length - (binary.Length % Vector<byte>.Count);
            for (int i = 0; i < vecEnd; i += Vector<byte>.Count)
            {
                if ((i & 0xFFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var v = new Vector<byte>(binary.Slice(i, Vector<byte>.Count));
                (Vector.LessThan(v, threshVec) & one).CopyTo(binary.Slice(i, Vector<byte>.Count));
            }

            for (int i = vecEnd; i < binary.Length; i++)
            {
                binary[i] = binary[i] < threshold ? (byte)1 : (byte)0;
            }
        }
        else
        {
            for (int i = 0; i < binary.Length; i++)
            {
                if ((i & 0xFFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                binary[i] = binary[i] < threshold ? (byte)1 : (byte)0;
            }
        }
    }

    private static bool TryDecodeQrFromBinary(
        ReadOnlySpan<byte> binary,
        int stride,
        RectInt region,
        out string? decoded,
        out RectInt bbox,
        CancellationToken cancellationToken)
    {
        decoded = null;
        bbox = default;
        int width = region.Width;
        int height = region.Height;

        // Find bounding box of dark modules and estimate module size from top-left finder pattern.
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = binary.Slice(((region.Y + y) * stride) + region.X, width);
            for (int x = 0; x < width; x++)
            {
                if (row[x] != 0)
                {
                    if (x < minX)
                    {
                        minX = x;
                    }

                    if (x > maxX)
                    {
                        maxX = x;
                    }

                    if (y < minY)
                    {
                        minY = y;
                    }

                    if (y > maxY)
                    {
                        maxY = y;
                    }
                }
            }
        }

        if (maxX <= minX + 14 || maxY <= minY + 14)
        {
            return false;
        }

        int boxW = maxX - minX + 1;
        int boxH = maxY - minY + 1;
        bbox = new RectInt(minX, minY, boxW, boxH);

        // Estimate module size by measuring the top-left finder top border run length (7 modules wide).
        int topRun = 0;
        var firstRow = binary.Slice(((region.Y + minY) * stride) + region.X, width);
        for (int x = minX; x <= maxX && firstRow[x] != 0; x++)
        {
            topRun++;
        }

        if (topRun < 7)
        {
            return false;
        }

        double moduleSize = topRun / 7.0;
        int approxDim = (int)Math.Round(((boxW + boxH) * 0.5) / moduleSize);
        int version = Math.Clamp((int)Math.Round((approxDim - 17) / 4.0), 1, 10);
        int dim = 17 + (4 * version);

        double stepX = (double)boxW / dim;
        double stepY = (double)boxH / dim;

        bool[,] grid = new bool[dim, dim];
        for (int r = 0; r < dim; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sy = Math.Clamp(minY + (int)((r + 0.5) * stepY), 0, height - 1);
            for (int c = 0; c < dim; c++)
            {
                int sx = Math.Clamp(minX + (int)((c + 0.5) * stepX), 0, width - 1);
                grid[r, c] = binary[((region.Y + sy) * stride) + region.X + sx] != 0;
            }
        }

        // Verify top-left, top-right, bottom-left finder centers are dark.
        if (!grid[3, 3] || !grid[3, dim - 4] || !grid[dim - 4, 3])
        {
            return false;
        }

        int rawFormat = ReadFormatBits(grid);
        int unmaskedFormat = rawFormat ^ 0x5412;
        int formatData = (unmaskedFormat >> 10) & 0x1F;
        int ecLevel = (formatData >> 3) & 0x03;
        int maskPattern = formatData & 0x07;

        bool[,] isFunc = BuildFunctionPatternMap(dim, version);
        int maxCodewords = DataCodewordTable[version - 1, ecLevel];
        byte[] codewords = new byte[maxCodewords];
        int bitIdx = 0;
        bool upward = true;

        for (int right = dim - 1; right >= 1 && bitIdx < maxCodewords * 8; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (int v = 0; v < dim && bitIdx < maxCodewords * 8; v++)
            {
                int r = upward ? (dim - 1 - v) : v;
                for (int j = 0; j < 2 && bitIdx < maxCodewords * 8; j++)
                {
                    int c = right - j;
                    if (isFunc[r, c])
                    {
                        continue;
                    }

                    bool bit = grid[r, c] ^ EvaluateMask(maskPattern, r, c);
                    if (bit)
                    {
                        codewords[bitIdx >> 3] |= (byte)(1 << (7 - (bitIdx & 7)));
                    }

                    bitIdx++;
                }
            }

            upward = !upward;
        }

        return TryDecodeQrBitstream(codewords, version, out decoded);
    }

    internal static bool TryDecodeQrBitstream(ReadOnlySpan<byte> codewords, int version, out string? text)
    {
        text = null;
        int bitPos = 0;
        int totalBits = codewords.Length * 8;
        var sb = new StringBuilder();

        while (bitPos + 4 <= totalBits)
        {
            int mode = ReadBits(codewords, ref bitPos, 4);
            if (mode == 0)
            {
                break; // Terminator
            }

            if (mode == 0b0100)
            {
                // Byte mode
                int countBits = version <= 9 ? 8 : 16;
                if (bitPos + countBits > totalBits)
                {
                    return false;
                }

                int count = ReadBits(codewords, ref bitPos, countBits);
                if (count < 0 || bitPos + (count * 8) > totalBits)
                {
                    return false;
                }

                byte[] bytes = ArrayPool<byte>.Shared.Rent(count);
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        bytes[i] = (byte)ReadBits(codewords, ref bitPos, 8);
                    }

                    sb.Append(Encoding.UTF8.GetString(bytes, 0, count));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }
            }
            else if (mode == 0b0010)
            {
                // Alphanumeric mode: pairs encode 45*a + b (0..2024 in 11 bits);
                // values 2025..2047 are invalid and would index past AlphanumericTable.
                int countBits = version <= 9 ? 9 : 11;
                if (bitPos + countBits > totalBits)
                {
                    return false;
                }

                int count = ReadBits(codewords, ref bitPos, countBits);
                while (count >= 2 && bitPos + 11 <= totalBits)
                {
                    int v = ReadBits(codewords, ref bitPos, 11);
                    int hi = v / AlphanumericTable.Length;
                    if (hi >= AlphanumericTable.Length)
                    {
                        return false;
                    }

                    sb.Append(AlphanumericTable[hi]);
                    sb.Append(AlphanumericTable[v % AlphanumericTable.Length]);
                    count -= 2;
                }

                if (count == 1 && bitPos + 6 <= totalBits)
                {
                    int v = ReadBits(codewords, ref bitPos, 6);
                    if (v >= AlphanumericTable.Length)
                    {
                        return false;
                    }

                    sb.Append(AlphanumericTable[v]);
                }
            }
            else if (mode == 0b0001)
            {
                // Numeric mode: 3 digits <= 999, 2 digits <= 99, 1 digit <= 9.
                int countBits = version <= 9 ? 10 : 12;
                if (bitPos + countBits > totalBits)
                {
                    return false;
                }

                int count = ReadBits(codewords, ref bitPos, countBits);
                while (count >= 3 && bitPos + 10 <= totalBits)
                {
                    int v = ReadBits(codewords, ref bitPos, 10);
                    if (v >= 1000)
                    {
                        return false;
                    }

                    sb.Append(v.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
                    count -= 3;
                }

                if (count == 2 && bitPos + 7 <= totalBits)
                {
                    int v = ReadBits(codewords, ref bitPos, 7);
                    if (v >= 100)
                    {
                        return false;
                    }

                    sb.Append(v.ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (count == 1 && bitPos + 4 <= totalBits)
                {
                    int v = ReadBits(codewords, ref bitPos, 4);
                    if (v >= 10)
                    {
                        return false;
                    }

                    sb.Append(v.ToString("D1", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            else
            {
                break;
            }
        }

        if (sb.Length == 0)
        {
            return false;
        }

        text = sb.ToString();
        return true;
    }

    private static bool[,] BuildFunctionPatternMap(int dim, int version)
    {
        bool[,] isFunc = new bool[dim, dim];
        MarkRect(isFunc, 0, 0, 9, 9, dim);
        MarkRect(isFunc, dim - 8, 0, 8, 9, dim);
        MarkRect(isFunc, 0, dim - 8, 9, 8, dim);

        for (int i = 0; i < dim; i++)
        {
            isFunc[6, i] = true;
            isFunc[i, 6] = true;
        }

        if (version >= 2)
        {
            int ax = dim - 7;
            int ay = dim - 7;
            MarkRect(isFunc, ax - 2, ay - 2, 5, 5, dim);
        }

        return isFunc;
    }

    private static void MarkRect(bool[,] map, int x0, int y0, int w, int h, int dim)
    {
        for (int y = Math.Max(0, y0); y < Math.Min(dim, y0 + h); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(dim, x0 + w); x++)
            {
                map[y, x] = true;
            }
        }
    }

    private static void PlaceFinderPattern(bool[,] modules, bool[,] isFunc, int x0, int y0, int dim)
    {
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int x = x0 + dx;
                int y = y0 + dy;
                if (x < 0 || x >= dim || y < 0 || y >= dim)
                {
                    continue;
                }

                isFunc[y, x] = true;
                if (dx >= 0 && dx <= 6 && dy >= 0 && dy <= 6)
                {
                    int dist = Math.Max(Math.Abs(dx - 3), Math.Abs(dy - 3));
                    modules[y, x] = dist != 2;
                }
            }
        }
    }

    private static void WriteFormatBits(bool[,] modules, int dim, int formatBits)
    {
        int[] rCoords = { 8, 8, 8, 8, 8, 8, 8, 8, 7, 5, 4, 3, 2, 1, 0 };
        int[] cCoords = { 0, 1, 2, 3, 4, 5, 7, 8, 8, 8, 8, 8, 8, 8, 8 };
        for (int i = 0; i < 15; i++)
        {
            bool bit = ((formatBits >> (14 - i)) & 1) != 0;
            modules[rCoords[i], cCoords[i]] = bit;
        }

        for (int i = 0; i < 8; i++)
        {
            modules[8, dim - 1 - i] = ((formatBits >> i) & 1) != 0;
        }

        for (int i = 0; i < 7; i++)
        {
            modules[dim - 7 + i, 8] = ((formatBits >> (14 - i)) & 1) != 0;
        }
    }

    private static int ReadFormatBits(bool[,] grid)
    {
        int[] rCoords = { 8, 8, 8, 8, 8, 8, 8, 8, 7, 5, 4, 3, 2, 1, 0 };
        int[] cCoords = { 0, 1, 2, 3, 4, 5, 7, 8, 8, 8, 8, 8, 8, 8, 8 };
        int bits = 0;
        for (int i = 0; i < 15; i++)
        {
            bits = (bits << 1) | (grid[rCoords[i], cCoords[i]] ? 1 : 0);
        }

        return bits;
    }

    private static bool EvaluateMask(int mask, int r, int c)
        => mask switch
        {
            0 => ((r + c) & 1) == 0,
            1 => (r & 1) == 0,
            2 => c % 3 == 0,
            3 => (r + c) % 3 == 0,
            4 => (((r / 2) + (c / 3)) & 1) == 0,
            5 => ((r * c) & 1) + ((r * c) % 3) == 0,
            6 => ((((r * c) & 1) + ((r * c) % 3)) & 1) == 0,
            7 => ((((r + c) & 1) + ((r * c) % 3)) & 1) == 0,
            _ => false,
        };

    private static void WriteBits(Span<byte> buf, ref int bitPos, int val, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if (((val >> i) & 1) != 0)
            {
                buf[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
            }

            bitPos++;
        }
    }

    private static int ReadBits(ReadOnlySpan<byte> buf, ref int bitPos, int count)
    {
        int val = 0;
        for (int i = 0; i < count; i++)
        {
            int b = (buf[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
            val = (val << 1) | b;
            bitPos++;
        }

        return val;
    }
}
