// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>Where the image shown in the editor came from.</summary>
public enum ImageEditOrigin
{
    /// <summary>A fresh screen capture (region / window / full screen / scroll).</summary>
    Capture = 0,

    /// <summary>An image taken from the clipboard.</summary>
    Clipboard = 1,

    /// <summary>An image file opened from disk (dialog, path argument, or drag-and-drop).</summary>
    File = 2,

    /// <summary>An entry reopened from the screenshot history.</summary>
    History = 3,

    /// <summary>A pinned floating image reopened for editing.</summary>
    Pin = 4,
}
