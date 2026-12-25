// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>Background preset for export beautification.</summary>
public enum BeautifyBackgroundPreset
{
    /// <summary>Solid color from <see cref="SnipSettings.BeautifyBackgroundColorHex"/> (or transparent when empty).</summary>
    Solid = 0,

    /// <summary>Deep blue ocean gradient.</summary>
    Ocean = 1,

    /// <summary>Warm orange-pink-violet sunset gradient.</summary>
    Sunset = 2,

    /// <summary>Emerald-cyan-indigo aurora gradient.</summary>
    Aurora = 3,

    /// <summary>Soft pastel lavender gradient.</summary>
    Lavender = 4,

    /// <summary>Dark neutral graphite gradient.</summary>
    Graphite = 5,
}
