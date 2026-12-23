// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Core;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// The last confirmed capture selection, in virtual-desktop physical pixels,
/// plus the monitor it was taken on (device name, physical bounds, DPI scale
/// at capture time). Physical pixels are DPI-independent: a pure DPI change
/// keeps the same rect, while a resolution/layout change is resolved
/// proportionally by <see cref="LastSelectionResolver"/>.
/// </summary>
internal sealed record LastSelection(
    Int32Rect PhysicalRect,
    string MonitorDeviceName,
    Int32Rect MonitorBounds,
    double DpiScale);
