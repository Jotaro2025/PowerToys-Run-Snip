// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

internal static partial class QrAndBarcodeScanner
{
    private const ushort Code128StopPattern = 0x18EB;

    // Standard 11-module bit patterns for Code-128 values 0..105 (and 13-bit Stop = 0x18EB).
    private static readonly ushort[] Code128Patterns =
    {
        0x6CC, 0x66C, 0x666, 0x498, 0x48C, 0x44C, 0x4C8, 0x4C4, 0x464, 0x648,
        0x644, 0x624, 0x59C, 0x4DC, 0x4CE, 0x5CC, 0x4EC, 0x4E6, 0x672, 0x65C,
        0x64E, 0x6E4, 0x674, 0x76E, 0x74C, 0x72C, 0x726, 0x764, 0x734, 0x732,
        0x6D8, 0x6C6, 0x636, 0x518, 0x458, 0x446, 0x588, 0x468, 0x462, 0x688,
        0x628, 0x622, 0x5B8, 0x58E, 0x46E, 0x5D8, 0x5C6, 0x476, 0x776, 0x68E,
        0x62E, 0x6E8, 0x6E2, 0x6EE, 0x758, 0x746, 0x716, 0x768, 0x762, 0x71A,
        0x77A, 0x642, 0x78A, 0x530, 0x50C, 0x4B0, 0x486, 0x42C, 0x426, 0x590,
        0x584, 0x4D0, 0x4C2, 0x434, 0x432, 0x612, 0x650, 0x7BA, 0x614, 0x47A,
        0x53C, 0x4BC, 0x49E, 0x5E4, 0x4F4, 0x4F2, 0x7A4, 0x794, 0x792, 0x6DE,
        0x6F6, 0x7B6, 0x578, 0x51E, 0x45E, 0x5E8, 0x5E2, 0x7A8, 0x7A2, 0x5DE,
        0x5EE, 0x75E, 0x7AE, 0x684, 0x690, 0x69C,
    };

    internal static byte[] RenderCode128Bgra(string payload, int moduleWidth, int barHeight, int quietZoneModules, out int width, out int height, out int stride)
    {
        var values = new List<int>(payload.Length + 3) { 104 }; // Start Code B
        int checksum = 104;
        for (int i = 0; i < payload.Length; i++)
        {
            int v = Math.Clamp(payload[i] - 32, 0, 94);
            values.Add(v);
            checksum += (i + 1) * v;
        }

        values.Add(checksum % 103);

        int totalModules = (quietZoneModules * 2) + (values.Count * 11) + 13;
        width = totalModules * moduleWidth;
        height = barHeight;
        stride = width * 4;
        byte[] bgra = new byte[stride * height];
        bgra.AsSpan().Fill(255);

        int modIdx = quietZoneModules;
        for (int s = 0; s < values.Count; s++)
        {
            ushort pat = Code128Patterns[values[s]];
            for (int b = 10; b >= 0; b--)
            {
                if (((pat >> b) & 1) != 0)
                {
                    FillBarModule(bgra, stride, height, modIdx, moduleWidth);
                }

                modIdx++;
            }
        }

        for (int b = 12; b >= 0; b--)
        {
            if (((Code128StopPattern >> b) & 1) != 0)
            {
                FillBarModule(bgra, stride, height, modIdx, moduleWidth);
            }

            modIdx++;
        }

        return bgra;
    }

    private static void FillBarModule(byte[] bgra, int stride, int height, int modIdx, int moduleWidth)
    {
        int x0 = modIdx * moduleWidth;
        for (int y = 0; y < height; y++)
        {
            int rowOff = y * stride;
            for (int dx = 0; dx < moduleWidth; dx++)
            {
                int off = rowOff + ((x0 + dx) * 4);
                bgra[off + 0] = 0;
                bgra[off + 1] = 0;
                bgra[off + 2] = 0;
                bgra[off + 3] = 255;
            }
        }
    }

    private static bool TryDecodeCode128FromBinary(
        ReadOnlySpan<byte> binary,
        int width,
        int height,
        out string? text,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        text = null;
        int midY = height / 2;
        var row = binary.Slice(midY * width, width);

        int firstBar = -1, lastBar = -1;
        for (int x = 0; x < width; x++)
        {
            if (row[x] != 0)
            {
                if (firstBar < 0)
                {
                    firstBar = x;
                }

                lastBar = x;
            }
        }

        if (firstBar < 0 || lastBar - firstBar < 35)
        {
            return false;
        }

        // First bar of Start-B is 2 modules wide.
        int firstRun = 0;
        for (int x = firstBar; x <= lastBar && row[x] != 0; x++)
        {
            firstRun++;
        }

        if (firstRun < 2)
        {
            return false;
        }

        double modW = firstRun / 2.0;
        int totalMods = (int)Math.Round((lastBar - firstBar + 1) / modW);
        if (totalMods < 35 || (totalMods - 13) % 11 != 0)
        {
            return false;
        }

        int symbolCount = (totalMods - 13) / 11;
        if (symbolCount < 3)
        {
            return false;
        }

        int startPat = ReadCode128Pattern(row, width, firstBar, modW, 0, 11);
        if (startPat != Code128Patterns[104])
        {
            return false;
        }

        int stopPat = ReadCode128Pattern(row, width, firstBar, modW, symbolCount * 11, 13);
        if (stopPat != Code128StopPattern)
        {
            return false;
        }

        var sb = new StringBuilder(symbolCount - 2);
        int checksum = 104;
        for (int s = 1; s < symbolCount; s++)
        {
            int pat = ReadCode128Pattern(row, width, firstBar, modW, s * 11, 11);
            int val = Array.IndexOf(Code128Patterns, (ushort)pat);
            if (val < 0)
            {
                return false;
            }

            if (s == symbolCount - 1)
            {
                if ((checksum % 103) != val)
                {
                    return false;
                }
            }
            else if (val <= 94)
            {
                sb.Append((char)(val + 32));
                checksum += s * val;
            }
        }

        if (sb.Length == 0)
        {
            return false;
        }

        text = sb.ToString();
        return true;
    }

    private static int ReadCode128Pattern(ReadOnlySpan<byte> row, int width, int firstBar, double modW, int modStart, int bitCount)
    {
        int pat = 0;
        for (int i = 0; i < bitCount; i++)
        {
            int sx = Math.Clamp(firstBar + (int)(((modStart + i) + 0.5) * modW), 0, width - 1);
            pat = (pat << 1) | (row[sx] != 0 ? 1 : 0);
        }

        return pat;
    }
}
