// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Core;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>How a stored selection mapped onto the current display layout.</summary>
internal enum LastSelectionResolution
{
    /// <summary>Same monitor, same bounds: the rect is reused verbatim.</summary>
    Exact,

    /// <summary>Same monitor, changed bounds: scaled proportionally to the new bounds.</summary>
    ScaledToMonitor,

    /// <summary>
    /// Monitor gone or rect partly off-desktop: clamped/translated into the
    /// current desktop (size preserved when it fits, shrunk when it does not).
    /// </summary>
    ClampedToDesktop,

    /// <summary>Nothing usable (no stored selection, no monitors, or too small).</summary>
    Unavailable,
}
