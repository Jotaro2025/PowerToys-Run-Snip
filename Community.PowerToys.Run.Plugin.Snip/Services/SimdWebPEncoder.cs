// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// WebP encoding through the bundled Sdcb.SimdCodecs codec, so saving WebP
/// works on stock Windows (which ships only a WebP decoder). Lossy VP8 with
/// an alpha plane when the image is transparent.
/// </summary>
public sealed class SimdWebPEncoder : IWebPEncoder
{
    public void Encode(BitmapSource bitmap, Stream stream, int quality)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            SimdImageCodec.Encode(bitmap, stream, ImageFileFormat.WebP, quality);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
        {
            throw new WebPEncoderUnavailableException(Properties.Resources.msg_webp_unavailable, ex);
        }
    }
}
