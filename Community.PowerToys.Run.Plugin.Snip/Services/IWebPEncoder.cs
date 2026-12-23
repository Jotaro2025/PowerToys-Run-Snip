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
/// (<see cref="WicWebPEncoder"/>) uses whatever WIC WebP encoder is
/// registered on the system; a future bundled codec (e.g. libwebp) can be
/// dropped in here without touching the save paths.
/// </summary>
public interface IWebPEncoder
{
    /// <summary>Encodes <paramref name="bitmap"/> as WebP into <paramref name="stream"/>.</summary>
    /// <exception cref="WebPEncoderUnavailableException">No usable WebP encoder.</exception>
    void Encode(BitmapSource bitmap, Stream stream);
}
