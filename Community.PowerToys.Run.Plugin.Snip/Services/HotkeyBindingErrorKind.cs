// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Why one hotkey binding is not usable.</summary>
internal enum HotkeyBindingErrorKind
{
    /// <summary>The text is not a valid modifier+key combination.</summary>
    InvalidFormat,

    /// <summary>Another Snip action already uses the same combination.</summary>
    Duplicate,

    /// <summary>
    /// The combination is reserved inside Run (Ctrl+Shift+S opens the Snip
    /// settings from a result's context menu); registering it globally
    /// would intercept that accelerator.
    /// </summary>
    Reserved,
}
