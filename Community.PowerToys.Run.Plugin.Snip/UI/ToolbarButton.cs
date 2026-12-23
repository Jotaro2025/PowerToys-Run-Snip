// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Compact icon button with rounded chrome, hover/press/active feedback.
/// Keyboard-operable: Tab reaches it, Enter/Space activate it, arrow keys
/// move focus to the neighbouring toolbar control, and the tooltip doubles
/// as the screen-reader name (<see cref="AutomationProperties.NameProperty"/>)
/// so every icon button announces what it does. Mouse clicks deliberately
/// do not steal keyboard focus (see <see cref="OnPreviewMouseLeftButtonDown"/>),
/// so clicking a tool while inline text editing is open does not commit
/// the text through a focus change.
/// </summary>
public sealed class ToolbarButton : Border
{
    private static readonly Color Accent = Color.FromRgb(72, 210, 110);
    private static readonly Color AccentDark = Color.FromRgb(48, 175, 85);
    private static readonly Color IconDefault = Color.FromRgb(210, 210, 214);
    private static readonly Color IconActive = Color.FromRgb(230, 255, 236);

    private readonly Path _icon;
    private bool _pressed;
    private bool _hover;
    private bool _keyboardFocused;

    public ToolbarButton()
    {
        Width = 28;
        Height = 28;
        MinWidth = 28;
        MinHeight = 28;
        Padding = new Thickness(5);
        CornerRadius = new CornerRadius(6);
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Cursor = Cursors.Hand;
        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, true);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Continue);

        _icon = new Path
        {
            Stretch = Stretch.Uniform,
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        Child = _icon;

        // Keep the screen-reader name in sync with the tooltip, including
        // dynamic tooltips (mosaic effect, scroll stop, GIF state).
        System.ComponentModel.DependencyPropertyDescriptor
            .FromProperty(ToolTipProperty, typeof(ToolbarButton))
            ?.AddValueChanged(this, OnToolTipChanged);
        SyncAutomationName();

        UpdateChrome();
    }

    public event EventHandler? Click;

    /// <summary>SVG-style path geometry data for the icon. Empty clears the icon.</summary>
    public string? Geometry
    {
        get => field;
        set
        {
            field = value;
            RebuildIcon();
        }
    }

    public bool IsActive
    {
        get => field;
        set
        {
            field = value;
            UpdateChrome();
        }
    }

    public bool IsAccent
    {
        get => field;
        set
        {
            field = value;
            UpdateChrome();
        }
    }

    private void OnToolTipChanged(object? sender, EventArgs e) => SyncAutomationName();

    private void SyncAutomationName()
    {
        if (ToolTip is string name && !string.IsNullOrWhiteSpace(name))
        {
            AutomationProperties.SetName(this, name);
        }
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        _keyboardFocused = true;
        UpdateChrome();
        base.OnGotKeyboardFocus(e);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        _keyboardFocused = false;
        _pressed = false;
        UpdateChrome();
        base.OnLostKeyboardFocus(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!IsEnabled)
        {
            base.OnKeyDown(e);
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
            case Key.Space:
                Click?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            case Key.Left:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Left));
                e.Handled = true;
                return;
            case Key.Right:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Right));
                e.Handled = true;
                return;
            case Key.Up:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Up));
                e.Handled = true;
                return;
            case Key.Down:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Down));
                e.Handled = true;
                return;
            default:
                base.OnKeyDown(e);
                return;
        }
    }

    /// <summary>
    /// Mouse press is handled in the tunnel phase and marked handled so
    /// WPF does not move keyboard focus to this button: focus stays where
    /// it was (inline text editor, canvas), and only Tab / arrow-key
    /// navigation focuses toolbar buttons. The bubble-phase handler below
    /// keeps the same press logic for directly raised events.
    /// </summary>
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!IsEnabled)
        {
            return;
        }

        _pressed = true;
        UpdateChrome();
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        _hover = true;
        UpdateChrome();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = false;
        _pressed = false;
        UpdateChrome();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!IsEnabled)
        {
            return;
        }

        _pressed = true;
        UpdateChrome();
        CaptureMouse();
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        // Click on release, never on press. A click handler may open a modal
        // dialog (e.g. the "translation engine not configured" warning); when
        // Click ran from the mouse-down event the physical mouse-up was
        // consumed by that dialog, so this method never ran and the
        // CaptureMouse() that followed the handler stuck forever -- every
        // later click anywhere was routed back to this button.
        bool wasPressed = _pressed;
        _pressed = false;
        ReleaseMouseCapture();
        UpdateChrome();
        if (wasPressed)
        {
            Click?.Invoke(this, EventArgs.Empty);
        }

        e.Handled = true;
        base.OnMouseLeftButtonUp(e);
    }

    private void RebuildIcon()
    {
        if (string.IsNullOrEmpty(Geometry) || _icon == null)
        {
            return;
        }

        _icon.Data = System.Windows.Media.Geometry.Parse(Geometry);
        UpdateChrome();
    }

    private void UpdateChrome()
    {
        if (_icon == null)
        {
            return;
        }

        if (IsAccent)
        {
            Background = new SolidColorBrush(_pressed ? AccentDark : Accent);
            BorderBrush = _keyboardFocused ? Brushes.White : Brushes.Transparent;
            BorderThickness = new Thickness(_keyboardFocused ? 1.5 : 0);
            _icon.Stroke = Brushes.White;
            _icon.Fill = null;
            return;
        }

        if (IsActive)
        {
            Background = new SolidColorBrush(Color.FromArgb(48, 72, 210, 110));
            BorderBrush = new SolidColorBrush(Color.FromArgb(150, 72, 210, 110));
            BorderThickness = new Thickness(1);
            _icon.Stroke = new SolidColorBrush(IconActive);
        }
        else if (_pressed)
        {
            Background = new SolidColorBrush(Color.FromArgb(55, 200, 200, 210));
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 200, 200, 210));
            BorderThickness = new Thickness(1);
            _icon.Stroke = new SolidColorBrush(IconDefault);
        }
        else if (_hover)
        {
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 200, 200, 210));
            BorderThickness = new Thickness(1);
            _icon.Stroke = new SolidColorBrush(Color.FromRgb(230, 230, 235));
        }
        else
        {
            Background = Brushes.Transparent;
            BorderBrush = Brushes.Transparent;
            BorderThickness = new Thickness(0);
            _icon.Stroke = new SolidColorBrush(IconDefault);
        }

        if (_keyboardFocused)
        {
            // Visible focus ring for keyboard users, on top of any
            // active/hover background.
            BorderBrush = new SolidColorBrush(Accent);
            BorderThickness = new Thickness(1.5);
        }

        _icon.Fill = null;
    }
}
