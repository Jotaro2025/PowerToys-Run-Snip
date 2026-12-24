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
    private IInputElement? _shortcutHelpPreviousFocus;

    /// <summary>True while the keyboard-shortcut help panel is open.</summary>
    private bool IsShortcutHelpOpen => _shortcutHelpPanel is { Visibility: Visibility.Visible };

    /// <summary>
    /// Shows the bilingual keyboard-shortcut list as an overlay panel
    /// (toolbar ? button, ? key, or F1). It is not part of the captured
    /// image and is modal to both keyboard and mouse while open:
    /// Enter/Esc/Space/?/F1 or a click outside the panel close it
    /// instead of confirming/cancelling/drawing underneath, and other
    /// shortcuts are swallowed.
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
                VerticalAlignment = VerticalAlignment.Center,
            };
            var body = new TextBlock
            {
                Text = Properties.Resources.help_body,
                FontSize = 13,
                LineHeight = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(225, 225, 230)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
            };
            _shortcutHelpBody = body;

            // ToolbarButton, not a stock Button/ScrollViewer: this window
            // runs on the dedicated snip STA, where resolving PowerToys
            // Run's implicit Fluent styles across dispatchers is unsafe
            // (same reason the inline text box carries its own template).
            // It sits in the header row, not below the body: on a short
            // (high-DPI) monitor the panel height is capped and a
            // bottom-placed close button was clipped out of reach.
            _shortcutHelpCloseButton = new ToolbarButton
            {
                Geometry = ToolIcons.Cancel,
                ToolTip = Properties.Resources.help_close,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            _shortcutHelpCloseButton.Click += (sender, e) => HideShortcutHelp();

            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(title, 0);
            Grid.SetColumn(_shortcutHelpCloseButton, 1);
            header.Children.Add(title);
            header.Children.Add(_shortcutHelpCloseButton);

            var stack = new StackPanel();
            stack.Children.Add(header);
            stack.Children.Add(body);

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

            // Mouse modality: a left click anywhere outside the panel
            // dismisses it and is swallowed, instead of starting a
            // selection drag / annotation / toolbar action underneath.
            PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDownWhileHelp;
        }

        if (!IsShortcutHelpOpen)
        {
            _shortcutHelpPreviousFocus = Keyboard.FocusedElement;
        }

        // Center on the monitor holding the selection, clamped inside it.
        var area = MonitorAreaFor(_hasSelection ? _selection : new Rect(0, 0, _logicalSize.Width, _logicalSize.Height));

        // Visible BEFORE measuring: a Collapsed element measures to
        // 0x0, so every reopen after the first centered a zero-size
        // panel and the real panel hung off the monitor's center
        // toward the bottom-right.
        _shortcutHelpPanel.Visibility = Visibility.Visible;

        double maxHeight = System.Math.Max(160, area.Height - 32);
        double measureWidth = System.Math.Min(560, System.Math.Max(240, area.Width - 32));
        if (_shortcutHelpBody != null)
        {
            // Compact tiers, shrunk until the whole list fits the
            // capped height: a 720p monitor at 200% DPI is only
            // 360 DIP tall, where even the 10.5pt tier overflowed and
            // clipped the last lines (there is no scroll viewer).
            (double FontSize, double LineHeight)[] tiers =
            [
                (13, 20),
                (11, 16),
                (10.5, 14.5),
                (9.5, 13),
                (8.5, 11.5),
            ];
            int tier = area.Height < 420 ? 2 : area.Height < 560 ? 1 : 0;

            // Measure uncapped so DesiredSize reports the true height
            // the tier needs; the cap is reapplied afterwards.
            _shortcutHelpPanel.MaxHeight = double.PositiveInfinity;
            while (true)
            {
                _shortcutHelpBody.FontSize = tiers[tier].FontSize;
                _shortcutHelpBody.LineHeight = tiers[tier].LineHeight;
                _shortcutHelpPanel.Measure(new Size(measureWidth, double.PositiveInfinity));
                if (_shortcutHelpPanel.DesiredSize.Height <= maxHeight || tier >= tiers.Length - 1)
                {
                    break;
                }

                tier++;
            }
        }
        else
        {
            _shortcutHelpPanel.Measure(new Size(measureWidth, double.PositiveInfinity));
        }

        _shortcutHelpPanel.MaxHeight = maxHeight;
        var desired = _shortcutHelpPanel.DesiredSize;
        var size = new Size(
            System.Math.Min(desired.Width, measureWidth),
            System.Math.Min(desired.Height, maxHeight));
        Canvas.SetLeft(_shortcutHelpPanel, area.X + System.Math.Max(8, (area.Width - size.Width) / 2));
        Canvas.SetTop(_shortcutHelpPanel, area.Y + System.Math.Max(8, (area.Height - size.Height) / 2));
        _shortcutHelpCloseButton?.Focus();
    }

    private void OnPreviewMouseLeftButtonDownWhileHelp(object sender, MouseButtonEventArgs e)
    {
        if (!IsShortcutHelpOpen || _shortcutHelpPanel == null)
        {
            return;
        }

        for (var current = e.OriginalSource as DependencyObject;
             current != null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, _shortcutHelpPanel))
            {
                return;
            }
        }

        HideShortcutHelp();
        e.Handled = true;
    }

    private void HideShortcutHelp()
    {
        if (_shortcutHelpPanel != null)
        {
            _shortcutHelpPanel.Visibility = Visibility.Collapsed;
        }

        // Return focus where it was (e.g. the toolbar help button a
        // keyboard user activated) instead of always dumping it on the
        // canvas; fall back to the canvas when that element is gone or
        // no longer focusable (toolbar hidden, button disabled).
        var previous = _shortcutHelpPreviousFocus;
        _shortcutHelpPreviousFocus = null;
        if (previous is not UIElement { IsVisible: true, IsEnabled: true, Focusable: true } element
            || ReferenceEquals(element, _shortcutHelpCloseButton)
            || !element.Focus())
        {
            // Focus() can still refuse (element leaving the tree);
            // never leave focus nowhere, where Enter confirms.
            _annoCanvas.Focus();
        }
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
