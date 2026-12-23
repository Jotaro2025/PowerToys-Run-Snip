// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Process-wide WebP encoder selection (bundled codec by default).</summary>
public static class WebPEncoding
{
    /// <summary>The encoder used by <see cref="PngEncoder"/> for <see cref="ImageFileFormat.WebP"/>.</summary>
    public static IWebPEncoder Encoder { get; set; } = new SimdWebPEncoder();
}
