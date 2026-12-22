// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>
/// Actions that can each own a configurable global hotkey. Values double as
/// Win32 hotkey-id offsets, so keep them stable and append-only.
/// </summary>
public enum HotkeyAction
{
    /// <summary>Region snip (the original single global hotkey).</summary>
    Region = 0,

    /// <summary>Full-screen capture with the selection pre-filled.</summary>
    FullScreen = 1,

    /// <summary>Active-window capture.</summary>
    ActiveWindow = 2,

    /// <summary>Open the screenshot-history window.</summary>
    History = 3,

    /// <summary>Edit the clipboard image.</summary>
    ClipboardEdit = 4,

    /// <summary>Region capture with the last selection pre-selected.</summary>
    RepeatLastSelection = 5,
}
