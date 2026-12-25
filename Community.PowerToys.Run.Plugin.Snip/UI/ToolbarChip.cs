// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Toolbar chip (color swatch, stroke-width dot, text-background and
/// aspect-ratio chips). Previously plain Borders: mouse-only, not
/// focusable, no automation pattern, and clicking one moved keyboard
/// focus off the inline text editor (committing it) while clicking a
/// <see cref="ToolbarButton"/> did not. Now shares the button contract;
/// the toolbar drives its colors through <see cref="SetChrome"/> so the
/// keyboard focus ring can overlay the selected/hover state.
/// </summary>
public sealed class ToolbarChip : ToolbarControlBase
{
    private static readonly Brush FocusBrush = CreateFocusBrush();

    private Brush? _chromeBackground;
    private Brush? _chromeBorderBrush;
    private Thickness _chromeBorderThickness;

    public ToolbarChip()
    {
        SyncNameFromToolTip = false;
        IsToggle = true;
    }

    /// <summary>Sets the resting/selected/hover colors; the focus ring overlays them.</summary>
    public void SetChrome(Brush? background, Brush? borderBrush, Thickness borderThickness)
    {
        _chromeBackground = background;
        _chromeBorderBrush = borderBrush;
        _chromeBorderThickness = borderThickness;
        UpdateChrome();
    }

    protected override void UpdateChrome()
    {
        Background = _chromeBackground;
        if (IsKeyboardFocusedVisual)
        {
            BorderBrush = FocusBrush;
            BorderThickness = new Thickness(2);
        }
        else
        {
            BorderBrush = _chromeBorderBrush;
            BorderThickness = _chromeBorderThickness;
        }
    }

    private static Brush CreateFocusBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(76, 194, 255));
        brush.Freeze();
        return brush;
    }
}
