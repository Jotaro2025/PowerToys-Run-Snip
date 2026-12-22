// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>
/// Describes how the screenshot editor should open.
/// </summary>
public sealed class EditRequest
{
    /// <summary>Default stroke color for tools. <c>null</c> = use UI default (red).</summary>
    public Color? DefaultStroke { get; init; } = Color.FromRgb(238, 32, 77);

    /// <summary>Default stroke width in DIPs.</summary>
    public double DefaultStrokeWidth { get; init; } = 3;

    /// <summary>If true, the toolbar offers a "Save" button in addition to "Done".</summary>
    public bool ShowSaveButton { get; init; } = true;

    /// <summary>Initial tool selected on toolbar (Select by default).</summary>
    public string InitialTool { get; init; } = ToolIds.Select;

    /// <summary>When true, toolbar shows the scroll-capture button (TDS-style).</summary>
    public bool EnableScrollCapture { get; init; } = true;

    /// <summary>
    /// Optional DIP selection applied when the overlay opens (full-screen / active-window).
    /// <c>null</c> = idle dim until the user drags a region.
    /// </summary>
    public Rect? InitialSelection { get; init; }

    /// <summary>When true, the toolbar shows the GIF record button.</summary>
    public bool EnableGifRecording { get; init; } = true;

    /// <summary>
    /// Editing an existing image (clipboard / file / history) instead of a fresh
    /// capture: the DIP rect the image occupies inside the overlay, centered and
    /// possibly scaled down. The selection starts as this rect and is clamped to
    /// it, window snapping is disabled, and scroll capture / GIF recording must
    /// be turned off via <see cref="EnableScrollCapture"/> /
    /// <see cref="EnableGifRecording"/> (they would capture the desktop behind
    /// the overlay). <c>null</c> = screenshot session.
    /// </summary>
    public Rect? ImageRect { get; init; }

    /// <summary>
    /// Source image pixels per overlay DIP when <see cref="ImageRect"/> is set
    /// (greater than the window DPI scale when a large image is scaled down to
    /// fit). Export, mosaic sampling and the magnifier map through this scale
    /// so output keeps the image's original resolution.
    /// </summary>
    public double SourcePixelsPerDip { get; init; }

    /// <summary>Recently picked custom colors shown in the toolbar / picker (most recent first).</summary>
    public IReadOnlyList<Color> RecentColors { get; init; } = [];

    /// <summary>Whether new text annotations get a rounded background.</summary>
    public bool TextBackgroundEnabled { get; init; }

    /// <summary>Text background color (when <see cref="TextBackgroundEnabled"/>).</summary>
    public Color TextBackgroundColor { get; init; } = Colors.Black;

    /// <summary>Text background opacity, 0-100 percent.</summary>
    public int TextBackgroundOpacityPercent { get; init; } = 55;
}
