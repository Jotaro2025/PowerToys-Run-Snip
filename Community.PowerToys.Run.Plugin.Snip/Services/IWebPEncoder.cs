// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Seam for WebP encoding. The default implementation
/// (<see cref="SimdWebPEncoder"/>) uses the bundled Sdcb.SimdCodecs codec,
/// so no system WIC WebP encoder is required.
/// </summary>
public interface IWebPEncoder
{
    /// <summary>Encodes <paramref name="bitmap"/> as WebP into <paramref name="stream"/>.</summary>
    /// <exception cref="WebPEncoderUnavailableException">No usable WebP encoder.</exception>
    /// <param name="bitmap">Image to encode.</param>
    /// <param name="stream">Destination stream.</param>
    /// <param name="quality">Lossy quality, 1-100.</param>
    void Encode(BitmapSource bitmap, Stream stream, int quality);
}
