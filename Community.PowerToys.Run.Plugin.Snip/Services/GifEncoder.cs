// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Minimal animated-GIF writer for region screen recording: per-frame median-cut
/// palettes (local color tables), LZW compression, per-frame delays in a
/// Graphic Control Extension. Frames are encoded one at a time to bound
/// temporary palette and index buffers.
/// </summary>
public static class GifEncoder
{
    /// <summary>Max delay between frames the encoder accepts (ms).</summary>
    public const int MaxDelayMs = 1000;

    /// <summary>
    /// Encodes an animated GIF from BGRA32 frames. All frames must share
    /// <paramref name="width"/>/<paramref name="height"/> and
    /// <paramref name="stride"/> &gt;= width*4.
    /// </summary>
    /// <param name="frames">Frame pixel buffers (BGRA32, top-down).</param>
    /// <param name="delaysMs">Per-frame delay in ms (clamped 10..1000; GIF stores cs).</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="stride">Bytes per frame row.</param>
    /// <param name="loopForever">Netscape loop extension when true (played once otherwise).</param>
    public static byte[] Encode(
        IReadOnlyList<byte[]> frames,
        IReadOnlyList<int> delaysMs,
        int width,
        int height,
        int stride,
        bool loopForever = true)
    {
        using var output = new MemoryStream();
        EncodeToStream(output, frames, delaysMs, width, height, stride, loopForever);
        return output.ToArray();
    }

    internal static void EncodeToStream(
        Stream ms,
        IReadOnlyList<byte[]> frames,
        IReadOnlyList<int> delaysMs,
        int width,
        int height,
        int stride,
        bool loopForever = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ms);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(delaysMs);
        if (frames.Count == 0 || frames.Count != delaysMs.Count)
        {
            throw new ArgumentException("frames and delaysMs must be non-empty and equal length.");
        }

        if (width <= 0 || height <= 0 || width > ushort.MaxValue || height > ushort.MaxValue || stride < checked(width * 4))
        {
            throw new ArgumentOutOfRangeException(nameof(width), "invalid frame geometry");
        }

        // Validate every frame up front: a short/null frame discovered
        // mid-encode would leave a truncated GIF in the output stream
        // (and, on the parallel path, an AggregateException).
        long minFrameBytes = ((long)stride * (height - 1)) + ((long)width * 4);
        foreach (byte[] frame in frames)
        {
            if (frame == null || frame.LongLength < minFrameBytes)
            {
                throw new ArgumentException("A frame buffer is shorter than its geometry.", nameof(frames));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        WriteHeader(ms);
        WriteLogicalScreenDescriptor(ms, width, height, globalColorTable: false);
        if (loopForever)
        {
            WriteNetscapeLoop(ms);
        }

        if (frames.Count == 1 || (long)width * height < 4096)
        {
            for (int f = 0; f < frames.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EncodeFrameToStream(ms, frames[f], delaysMs[f], width, height, stride, cancellationToken);
            }
        }
        else
        {
            // Encode in parallel batches and write each batch before
            // starting the next: holding every compressed frame at once
            // (the previous shape) could retain hundreds of MB for a
            // long recording on top of the raw frames themselves.
            int batchSize = Math.Max(1, Environment.ProcessorCount * 2);
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, frames.Count),
            };
            for (int start = 0; start < frames.Count; start += batchSize)
            {
                int count = Math.Min(batchSize, frames.Count - start);
                var encodedFrames = new byte[count][];
                Parallel.For(0, count, parallelOptions, i =>
                {
                    int f = start + i;
                    using var frameStream = new MemoryStream(
                        (int)Math.Clamp((long)width * height / 4, 4096, 64L * 1024 * 1024));
                    EncodeFrameToStream(frameStream, frames[f], delaysMs[f], width, height, stride, cancellationToken);
                    encodedFrames[i] = frameStream.ToArray();
                });

                for (int i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ms.Write(encodedFrames[i]);
                }
            }
        }

        ms.WriteByte(0x3B); // Trailer
    }

    private static void EncodeFrameToStream(
        Stream ms,
        byte[] frame,
        int delayMs,
        int width,
        int height,
        int stride,
        CancellationToken cancellationToken)
    {
        int delay = Math.Clamp(delayMs, 10, MaxDelayMs);
        int pixelCount = checked(width * height);
        byte[] indices = ArrayPool<byte>.Shared.Rent(pixelCount);
        try
        {
            var palette = MedianCutPaletteInto(frame, stride, width, height, indices.AsSpan(0, pixelCount), cancellationToken);
            WriteGraphicControlExtension(ms, delay);
            WriteImageDescriptor(ms, width, height, localColorTable: true);
            WriteLocalColorTable(ms, palette);
            WriteLzwImageData(ms, indices.AsSpan(0, pixelCount), palette.Count, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(indices);
        }
    }

    // ---------------------------------------------------------------- header
    private static void WriteHeader(Stream ms)
    {
        ms.WriteByte(0x47); // G
        ms.WriteByte(0x49); // I
        ms.WriteByte(0x46); // F
        ms.WriteByte(0x38); // 8
        ms.WriteByte(0x39); // 9
        ms.WriteByte(0x61); // a
    }

    private static void WriteLogicalScreenDescriptor(Stream ms, int width, int height, bool globalColorTable)
    {
        ms.WriteByte((byte)(width & 0xFF));
        ms.WriteByte((byte)((width >> 8) & 0xFF));
        ms.WriteByte((byte)(height & 0xFF));
        ms.WriteByte((byte)((height >> 8) & 0xFF));
        ms.WriteByte(globalColorTable ? (byte)0xF7 : (byte)0x70); // no GCT; 8-bit color res
        ms.WriteByte(0); // background color index
        ms.WriteByte(0); // pixel aspect ratio
    }

    private static void WriteNetscapeLoop(Stream ms)
    {
        ms.WriteByte(0x21); // extension
        ms.WriteByte(0xFF); // application
        ms.WriteByte(11);
        foreach (byte b in "NETSCAPE2.0"u8)
        {
            ms.WriteByte(b);
        }

        ms.WriteByte(3); // sub-block size
        ms.WriteByte(1); // loop sub-block id
        ms.WriteByte(0); // loop count lo (infinite)
        ms.WriteByte(0); // loop count hi
        ms.WriteByte(0); // block terminator
    }

    private static void WriteGraphicControlExtension(Stream ms, int delayMs)
    {
        int centis = Math.Max(1, delayMs / 10);
        ms.WriteByte(0x21); // extension
        ms.WriteByte(0xF9); // graphic control
        ms.WriteByte(4); // block size
        ms.WriteByte(0x04); // disposal = keep previous frame, no transparency
        ms.WriteByte((byte)(centis & 0xFF));
        ms.WriteByte((byte)((centis >> 8) & 0xFF));
        ms.WriteByte(0); // transparent index (unused)
        ms.WriteByte(0); // block terminator
    }

    private static void WriteImageDescriptor(Stream ms, int width, int height, bool localColorTable)
    {
        ms.WriteByte(0x2C); // image separator
        ms.WriteByte(0); // left
        ms.WriteByte(0);
        ms.WriteByte(0); // top
        ms.WriteByte(0);
        ms.WriteByte((byte)(width & 0xFF));
        ms.WriteByte((byte)((width >> 8) & 0xFF));
        ms.WriteByte((byte)(height & 0xFF));
        ms.WriteByte((byte)((height >> 8) & 0xFF));

        // Local color table with 256 entries (7), sorted unset.
        ms.WriteByte(localColorTable ? (byte)0x87 : (byte)0x07);
    }

    private static void WriteLocalColorTable(Stream ms, List<(byte B, byte G, byte R)> palette)
    {
        // Pad to 256 entries so the size bits stay 0b111.
        Span<byte> table = stackalloc byte[256 * 3];
        table.Clear();
        int count = Math.Min(256, palette.Count);
        for (int i = 0; i < count; i++)
        {
            var (b, g, r) = palette[i];
            int o = i * 3;
            table[o] = r;
            table[o + 1] = g;
            table[o + 2] = b;
        }

        ms.Write(table);
    }

    // --------------------------------------------------------------- palette

    /// <summary>
    /// Builds a ≤256-color palette via median cut over a subsampled pixel set,
    /// and maps every pixel to its palette index into <paramref name="indices"/>.
    /// </summary>
    internal static List<(byte B, byte G, byte R)> MedianCutPalette(
        byte[] bgra, int stride, int width, int height, out byte[] indices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        if (bgra.LongLength < (long)stride * height)
        {
            throw new ArgumentException("Frame buffer is shorter than its geometry.", nameof(bgra));
        }

        indices = new byte[checked(width * height)];
        return MedianCutPaletteInto(bgra, stride, width, height, indices, cancellationToken);
    }

    private static List<(byte B, byte G, byte R)> MedianCutPaletteInto(
        byte[] bgra, int stride, int width, int height, Span<byte> indices, CancellationToken cancellationToken)
    {
        const int BucketCount = 4096;
        var buckets = ArrayPool<(long B, long G, long R, int Count)>.Shared.Rent(BucketCount);
        var boxes = new List<List<(byte B, byte G, byte R)>> { new() };
        try
        {
            Array.Clear(buckets, 0, BucketCount);
            int sampleStepY = Math.Max(1, height / 128);
            for (int y = 0; y < height; y += sampleStepY)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rowOff = y * stride;
                for (int x = 0; x < width; x++)
                {
                    int o = rowOff + (x * 4);
                    int key = ((bgra[o] >> 4) << 8) | ((bgra[o + 1] >> 4) << 4) | (bgra[o + 2] >> 4);
                    ref var acc = ref buckets[key];
                    acc.B += bgra[o];
                    acc.G += bgra[o + 1];
                    acc.R += bgra[o + 2];
                    acc.Count++;
                }
            }

            // Median-cut the bucket representatives into ≤256 boxes.
            for (int k = 0; k < BucketCount; k++)
            {
                var (sb, sg, sr, count) = buckets[k];
                if (count > 0)
                {
                    boxes[0].Add(((byte)(sb / count), (byte)(sg / count), (byte)(sr / count)));
                }
            }
        }
        finally
        {
            ArrayPool<(long B, long G, long R, int Count)>.Shared.Return(buckets);
        }

        while (boxes.Count < 256)
        {
            // Split the box with the largest channel range.
            List<(byte B, byte G, byte R)>? best = null;
            int bestRange = 0, bestChannel = 0;
            foreach (var box in boxes)
            {
                if (box.Count < 2)
                {
                    continue;
                }

                byte bMin = 255, bMax = 0, gMin = 255, gMax = 0, rMin = 255, rMax = 0;
                foreach (var (b, g, r) in box)
                {
                    bMin = Math.Min(bMin, b);
                    bMax = Math.Max(bMax, b);
                    gMin = Math.Min(gMin, g);
                    gMax = Math.Max(gMax, g);
                    rMin = Math.Min(rMin, r);
                    rMax = Math.Max(rMax, r);
                }

                int rb = bMax - bMin, rg = gMax - gMin, rr = rMax - rMin;
                int range = Math.Max(rb, Math.Max(rg, rr));
                if (range > bestRange)
                {
                    bestRange = range;
                    best = box;
                    bestChannel = rb >= rg && rb >= rr ? 0 : (rg >= rr ? 1 : 2);
                }
            }

            if (best == null || bestRange == 0)
            {
                break;
            }

            best.Sort(bestChannel switch
            {
                0 => (a, b) => a.B.CompareTo(b.B),
                1 => (a, b) => a.G.CompareTo(b.G),
                _ => (a, b) => a.R.CompareTo(b.R),
            });
            int mid = best.Count / 2;
            var right = best.GetRange(mid, best.Count - mid);
            best.RemoveRange(mid, best.Count - mid);
            boxes.Add(right);
        }

        var palette = new List<(byte B, byte G, byte R)>(boxes.Count);
        foreach (var box in boxes)
        {
            long b = 0;
            long g = 0;
            long r = 0;
            foreach (var (pb, pg, pr) in box)
            {
                b += pb;
                g += pg;
                r += pr;
            }

            int n = Math.Max(1, box.Count);
            palette.Add(((byte)(b / n), (byte)(g / n), (byte)(r / n)));
        }

        // Map each pixel to the nearest palette entry (exact match via flat 12-bit
        // bucket LUT first, else linear scan on the small palette).
        Span<short> bucketToIndex = stackalloc short[4096];
        bucketToIndex.Fill(-1);
        for (int i = 0; i < palette.Count; i++)
        {
            var (b, g, r) = palette[i];
            bucketToIndex[((b >> 4) << 8) | ((g >> 4) << 4) | (r >> 4)] = (short)i;
        }

        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int rowOff = y * stride;
            int idxRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int o = rowOff + (x * 4);
                int key = ((bgra[o] >> 4) << 8) | ((bgra[o + 1] >> 4) << 4) | (bgra[o + 2] >> 4);
                short cachedIdx = bucketToIndex[key];
                if (cachedIdx < 0)
                {
                    byte idx = NearestIndex(palette, bgra[o], bgra[o + 1], bgra[o + 2]);
                    bucketToIndex[key] = idx;
                    indices[idxRow + x] = idx;
                }
                else
                {
                    indices[idxRow + x] = (byte)cachedIdx;
                }
            }
        }

        return palette;
    }

    private static byte NearestIndex(List<(byte B, byte G, byte R)> palette, byte b, byte g, byte r)
    {
        int best = 0;
        int bestDist = int.MaxValue;
        for (int i = 0; i < palette.Count; i++)
        {
            var (pb, pg, pr) = palette[i];
            int db = pb - b, dg = pg - g, dr = pr - r;
            int dist = (db * db) + (dg * dg) + (dr * dr);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }

        return (byte)best;
    }

    // ------------------------------------------------------------------- LZW
    private static void WriteLzwImageData(Stream ms, ReadOnlySpan<byte> indices, int paletteCount, CancellationToken cancellationToken)
    {
        const int HashSize = 8192;
        const int HashMask = HashSize - 1;

        int minCodeSize = paletteCount <= 2 ? 2 : 8;
        ms.WriteByte((byte)minCodeSize);

        // Compress into a reusable buffer writer, then emit as sub-blocks.
        var lzw = new ArrayBufferWriter<byte>(Math.Max(4096, indices.Length / 4));
        var clearCode = 1 << minCodeSize;
        var endCode = clearCode + 1;

        int codeSize = minCodeSize + 1;
        int nextCode = endCode + 1;
        int[] keys = ArrayPool<int>.Shared.Rent(HashSize);
        short[] values = ArrayPool<short>.Shared.Rent(HashSize);

        try
        {
            int bitBuf = 0;
            int bitCount = 0;
            void Emit(int code)
            {
                bitBuf |= code << bitCount;
                bitCount += codeSize;
                while (bitCount >= 8)
                {
                    var span = lzw.GetSpan(1);
                    span[0] = (byte)(bitBuf & 0xFF);
                    lzw.Advance(1);
                    bitBuf >>= 8;
                    bitCount -= 8;
                }
            }

            void ResetDict()
            {
                Array.Fill(keys, -1, 0, HashSize);
                nextCode = endCode + 1;
                codeSize = minCodeSize + 1;
            }

            Emit(clearCode);
            ResetDict();

            int prefix = indices[0];
            for (int i = 1; i < indices.Length; i++)
            {
                if ((i & 16383) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                byte b = indices[i];
                int key = (prefix << 8) | b;
                int slot = (int)(((uint)key * 2654435761u) >> 19) & HashMask;
                bool found = false;
                while (true)
                {
                    int existing = keys[slot];
                    if (existing < 0)
                    {
                        break;
                    }

                    if (existing == key)
                    {
                        prefix = values[slot];
                        found = true;
                        break;
                    }

                    slot = (slot + 1) & HashMask;
                }

                if (found)
                {
                    continue;
                }

                Emit(prefix);

                if (nextCode < 4096)
                {
                    keys[slot] = key;
                    values[slot] = (short)nextCode;
                    if (nextCode == (1 << codeSize) && codeSize < 12)
                    {
                        codeSize++;
                    }

                    nextCode++;
                }
                else
                {
                    Emit(clearCode);
                    ResetDict();
                }

                prefix = b;
            }

            Emit(prefix);
            Emit(endCode);
            if (bitCount > 0)
            {
                var span = lzw.GetSpan(1);
                span[0] = (byte)(bitBuf & 0xFF);
                lzw.Advance(1);
            }
        }
        finally
        {
            ArrayPool<short>.Shared.Return(values);
            ArrayPool<int>.Shared.Return(keys);
        }

        // Sub-block framing (max 255 bytes each).
        ReadOnlySpan<byte> bytes = lzw.WrittenSpan;
        int off = 0;
        while (off < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = Math.Min(255, bytes.Length - off);
            ms.WriteByte((byte)n);
            ms.Write(bytes.Slice(off, n));
            off += n;
        }

        ms.WriteByte(0); // block terminator
    }
}
