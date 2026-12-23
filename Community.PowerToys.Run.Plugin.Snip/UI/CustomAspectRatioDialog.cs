// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Small modal prompt for a custom selection aspect ratio ("21:9").
/// Opened by right-clicking the toolbar ratio chip; Enter confirms,
/// Escape cancels, and invalid input keeps the dialog open with a hint
/// instead of applying a ratio the geometry layer would reject.
/// </summary>
public sealed class CustomAspectRatioDialog : Window
{
    private readonly TextBox _input;
    private readonly TextBlock _hint;
    private readonly Button _okButton;

    public CustomAspectRatioDialog(string initialLabel)
    {
        Title = Properties.Resources.aspect_custom_title;
        Width = 300;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(32, 32, 36));
        Foreground = new SolidColorBrush(Color.FromRgb(230, 230, 234));
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;

        _input = new TextBox
        {
            Text = initialLabel,
            FontSize = 15,
            Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(Color.FromRgb(45, 45, 50)),
            Foreground = Foreground,
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 200, 200, 210)),
            CaretBrush = Foreground,
        };
        _input.TextChanged += (_, _) => Validate();
        _input.KeyDown += OnInputKeyDown;

        _hint = new TextBlock
        {
            Text = Properties.Resources.aspect_custom_hint,
            Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 178)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };

        _okButton = new Button
        {
            Content = "OK",
            MinWidth = 72,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = true,
        };
        _okButton.Click += (_, _) => Accept();

        var cancelButton = new Button
        {
            Content = Properties.Resources.common_cancel,
            MinWidth = 72,
            Padding = new Thickness(12, 5, 12, 5),
            IsCancel = true,
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(_okButton);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = Properties.Resources.aspect_custom_title,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
        });
        root.Children.Add(_input);
        root.Children.Add(_hint);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) =>
        {
            _input.Focus();
            _input.SelectAll();
            Validate();
        };
    }

    /// <summary>Parsed ratio value; valid only when the dialog returned true.</summary>
    public double Ratio { get; private set; }

    /// <summary>Normalized "W:H" label; valid only when the dialog returned true.</summary>
    public string RatioLabel { get; private set; } = string.Empty;

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Accept();
            e.Handled = true;
        }
    }

    private bool Validate()
    {
        bool valid = SelectionGeometry.TryParseCustomRatio(_input.Text, out _, out _);
        _okButton.IsEnabled = valid;
        _hint.Text = valid || string.IsNullOrWhiteSpace(_input.Text)
            ? Properties.Resources.aspect_custom_hint
            : Properties.Resources.aspect_custom_invalid;
        _hint.Foreground = new SolidColorBrush(valid || string.IsNullOrWhiteSpace(_input.Text)
            ? Color.FromRgb(170, 170, 178)
            : Color.FromRgb(255, 120, 120));
        return valid;
    }

    private void Accept()
    {
        if (!SelectionGeometry.TryParseCustomRatio(_input.Text, out double ratio, out string label))
        {
            Validate();
            return;
        }

        Ratio = ratio;
        RatioLabel = label;
        DialogResult = true;
        Close();
    }
}
