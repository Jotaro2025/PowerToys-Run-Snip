// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using ZstdSharp;

namespace FirefoxNmt.Internal;

/// <summary>
/// Zstandard compression helper (test fixtures / model records).
/// </summary>
internal static class ZstdHelper
{
    public static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(raw).ToArray();
    }
}
