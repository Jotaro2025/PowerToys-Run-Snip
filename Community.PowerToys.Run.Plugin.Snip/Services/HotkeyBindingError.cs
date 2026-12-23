// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// One validation problem. For <see cref="HotkeyBindingErrorKind.Duplicate"/>,
/// <see cref="OtherAction"/> is the action that claimed the combination first
/// and <see cref="Hotkey"/> its normalized display form; for invalid format,
/// <see cref="Detail"/> carries the parser's explanation.
/// </summary>
internal sealed record HotkeyBindingError(
    HotkeyAction Action,
    HotkeyBindingErrorKind Kind,
    HotkeyAction? OtherAction = null,
    string? Hotkey = null,
    string? Detail = null);
