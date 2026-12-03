// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.Benchmarks;

[MemoryDiagnoser]
public class GifEncoderBenchmarks
{
    private const int Width = 640;
    private const int Height = 480;
    private const int Stride = Width * 4;

    private List<byte[]> _frames = null!;
    private List<int> _delays = null!;

    [Params(1, 8)]
    public int FrameCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _frames = new List<byte[]>(FrameCount);
        _delays = new List<int>(FrameCount);
        var rng = new Random(42);
        for (int f = 0; f < FrameCount; f++)
        {
            var buf = new byte[Stride * Height];
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int o = (y * Stride) + (x * 4);
                    buf[o] = (byte)((x + f * 17) & 0xFF);
                    buf[o + 1] = (byte)((y + f * 31) & 0xFF);
                    buf[o + 2] = (byte)(((x ^ y) + rng.Next(8)) & 0xFF);
                    buf[o + 3] = 255;
                }
            }

            _frames.Add(buf);
            _delays.Add(80);
        }
    }

    [Benchmark]
    public byte[] EncodeGif() => GifEncoder.Encode(_frames, _delays, Width, Height, Stride);
}

[MemoryDiagnoser]
public class HdrToneMapperBenchmarks
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const int SourceStride = Width * 8;

    private byte[] _source = null!;
    private byte[] _dest = null!;

    [GlobalSetup]
    public void Setup()
    {
        _source = new byte[SourceStride * Height];
        _dest = new byte[Width * Height * 4];
        var halves = MemoryMarshal.Cast<byte, ushort>(_source.AsSpan());
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = ((y * Width) + x) * 4;
                halves[i] = BitConverter.HalfToUInt16Bits((Half)(x / (float)Width));
                halves[i + 1] = BitConverter.HalfToUInt16Bits((Half)(y / (float)Height));
                halves[i + 2] = BitConverter.HalfToUInt16Bits((Half)0.5f);
                halves[i + 3] = BitConverter.HalfToUInt16Bits((Half)1.0f);
            }
        }
    }

    [Benchmark]
    public void Convert1080p()
        => HdrToneMapper.ConvertRgba16ToBgra8(_source, SourceStride, _dest, Width, Height, 0.5);
}
