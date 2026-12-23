// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>Fixed width:height lock for region selection (session-only, not persisted).</summary>
public enum AspectRatioMode
{
    /// <summary>No lock; the selection follows the pointer exactly (default).</summary>
    Free = 0,

    /// <summary>16:9.</summary>
    SixteenNine = 1,

    /// <summary>4:3.</summary>
    FourThree = 2,

    /// <summary>1:1 (square).</summary>
    Square = 3,

    /// <summary>User-entered width:height (value lives on the toolbar, session-only).</summary>
    Custom = 4,
}
