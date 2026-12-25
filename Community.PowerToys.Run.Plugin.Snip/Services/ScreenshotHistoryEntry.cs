// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>One screenshot-history entry (metadata only; image bytes stay encrypted on disk).</summary>
public sealed record ScreenshotHistoryEntry
{
    public required string Id { get; init; }

    /// <summary>When the capture was confirmed/saved/copied (UTC).</summary>
    public required DateTimeOffset CreatedUtc { get; init; }

    public required int PixelWidth { get; init; }

    public required int PixelHeight { get; init; }

    /// <summary>Plaintext PNG size of the original image, in bytes.</summary>
    public required long ByteSize { get; init; }

    /// <summary>Plaintext PNG size of the thumbnail, in bytes.</summary>
    public required long ThumbnailByteSize { get; init; }

    /// <summary>
    /// Where the image came from. New entries are always
    /// <see cref="ImageEditOrigin.Capture"/> (only fresh captures are
    /// recorded); entries written by older versions may carry the other
    /// values and are still listed/reopenable.
    /// </summary>
    public required ImageEditOrigin Origin { get; init; }

    /// <summary>When true, this entry is starred/pinned and exempt from LRU and age-based eviction.</summary>
    public bool IsPinned { get; init; }

    /// <summary>
    /// Total bytes this entry counts against the history size cap.
    /// Saturating: sizes come from the on-disk index, and a tampered entry
    /// claiming near-<see cref="long.MaxValue"/> bytes must read as
    /// over-cap, not wrap negative and read as empty.
    /// </summary>
    [JsonIgnore]
    public long TotalByteSize
    {
        get
        {
            long a = Math.Max(0, ByteSize);
            long b = Math.Max(0, ThumbnailByteSize);
            return a > long.MaxValue - b ? long.MaxValue : a + b;
        }
    }
}
