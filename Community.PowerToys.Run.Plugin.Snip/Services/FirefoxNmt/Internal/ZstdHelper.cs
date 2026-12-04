// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ZstdSharp;

namespace FirefoxNmt.Internal;

/// <summary>
/// Zstandard compression/decompression helper backed by pure-C# <see cref="DecompressionStream"/> on .NET 10.
/// </summary>
internal static class ZstdHelper
{
    public static byte[] Decompress(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var zstd = new DecompressionStream(input);
        using var output = new MemoryStream();
        zstd.CopyTo(output);
        return output.ToArray();
    }

    public static byte[] Decompress(ReadOnlySpan<byte> compressed)
    {
        using var decompressor = new Decompressor();
        return decompressor.Unwrap(compressed).ToArray();
    }

    public static async Task DecompressFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        await using var input = File.OpenRead(sourcePath);
        await using var zstd = new DecompressionStream(input);
        await using var output = File.Create(destinationPath);
        await zstd.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    public static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(raw).ToArray();
    }
}
