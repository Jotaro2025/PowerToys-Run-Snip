// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class SnipWindow
{
    private Border? _shortcutHelpPanel;
    private ToolbarButton? _shortcutHelpCloseButton;
    private TextBlock? _shortcutHelpBody;

    /// <summary>True while the keyboard-shortcut help panel is open.</summary>
    private bool IsShortcutHelpOpen => _shortcutHelpPanel is { Visibility: Visibility.Visible };

    /// <summary>
    /// Shows the bilingual keyboard-shortcut list as an overlay panel
    /// (toolbar ? button, ? key, or F1). It is not part of the captured
    /// image: while open, Enter/Esc/?/F1 close it instead of confirming
    /// or cancelling the session, and other shortcuts are swallowed.
    /// </summary>
    private void ShowShortcutHelp()
    {
        if (_shortcutHelpPanel == null)
        {
            var title = new TextBlock
            {
                Text = Properties.Resources.help_title,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Margin = new Thickness(0, 0, 0, 10),
            };
            var body = new TextBlock
            {
                Text = Properties.Resources.help_body,
                FontSize = 13,
                LineHeight = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(225, 225, 230)),
                TextWrapping = TextWrapping.Wrap,
            };
            _shortcutHelpBody = body;

            // ToolbarButton, not a stock Button/ScrollViewer: this window
            // runs on the dedicated snip STA, where resolving PowerToys
            // Run's implicit Fluent styles across dispatchers is unsafe
            // (same reason the inline text box carries its own template).
            _shortcutHelpCloseButton = new ToolbarButton
            {
                Geometry = ToolIcons.Cancel,
                ToolTip = Properties.Resources.help_close,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0),
            };
            _shortcutHelpCloseButton.Click += (sender, e) => HideShortcutHelp();

            var stack = new StackPanel();
            stack.Children.Add(title);
            stack.Children.Add(body);
            stack.Children.Add(_shortcutHelpCloseButton);

            _shortcutHelpPanel = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(248, 26, 26, 29)),
                CornerRadius = new CornerRadius(12),
                BorderBrush = new SolidColorBrush(Color.FromArgb(60, 200, 200, 210)),
                BorderThickness = new Thickness(0.5),
                Padding = new Thickness(20, 16, 20, 16),
                MaxWidth = 560,
                Child = stack,
            };
            AutomationProperties.SetName(_shortcutHelpPanel, Properties.Resources.help_title);
            _root.Children.Add(_shortcutHelpPanel);
            Panel.SetZIndex(_shortcutHelpPanel, 60);
        }

        // Center on the monitor holding the selection, clamped inside it.
        var area = MonitorAreaFor(_hasSelection ? _selection : new Rect(0, 0, _logicalSize.Width, _logicalSize.Height));
        if (_shortcutHelpBody != null)
        {
            bool compact = area.Height < 560;
            _shortcutHelpBody.FontSize = compact ? 11 : 13;
            _shortcutHelpBody.LineHeight = compact ? 16 : 20;
        }

        _shortcutHelpPanel.MaxHeight = System.Math.Max(160, area.Height - 32);
        _shortcutHelpPanel.Measure(new Size(
            System.Math.Min(560, System.Math.Max(240, area.Width - 32)),
            System.Math.Max(160, area.Height - 32)));
        var size = _shortcutHelpPanel.DesiredSize;
        Canvas.SetLeft(_shortcutHelpPanel, area.X + System.Math.Max(8, (area.Width - size.Width) / 2));
        Canvas.SetTop(_shortcutHelpPanel, area.Y + System.Math.Max(8, (area.Height - size.Height) / 2));
        _shortcutHelpPanel.Visibility = Visibility.Visible;
        _shortcutHelpCloseButton?.Focus();
    }

    private void HideShortcutHelp()
    {
        if (_shortcutHelpPanel != null)
        {
            _shortcutHelpPanel.Visibility = Visibility.Collapsed;
        }

        _annoCanvas.Focus();
    }

    private void ToggleShortcutHelp()
    {
        if (IsShortcutHelpOpen)
        {
            HideShortcutHelp();
        }
        else
        {
            ShowShortcutHelp();
        }
    }
}
