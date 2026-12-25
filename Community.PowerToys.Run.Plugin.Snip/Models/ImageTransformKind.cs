// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>Orthogonal rotation and mirror transforms supported by the editor.</summary>
public enum ImageTransformKind
{
    /// <summary>Rotate 90 degrees clockwise.</summary>
    RotateClockwise = 0,

    /// <summary>Rotate 90 degrees counter-clockwise.</summary>
    RotateCounterClockwise = 1,

    /// <summary>Mirror left-to-right.</summary>
    FlipHorizontal = 2,

    /// <summary>Mirror top-to-bottom.</summary>
    FlipVertical = 3,
}
