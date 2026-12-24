// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Shared keyboard/mouse/automation behavior for the floating toolbar's
/// custom controls (<see cref="ToolbarButton"/> icon buttons and
/// <see cref="ToolbarChip"/> color/width/ratio chips). Stock WPF
/// controls cannot be used here: this window runs on the dedicated snip
/// STA, where resolving PowerToys Run's implicit Fluent styles across
/// dispatchers is unsafe, so these are plain Borders that reimplement
/// the button contract:
/// <list type="bullet">
/// <item>Tab reaches them, Enter activates, Space activates on release
/// (holding either must not auto-repeat the action — a held Enter on
/// the aspect/mosaic/text-background control would cycle/toggle it at
/// key-repeat rate), arrow keys move focus to the neighbouring
/// toolbar control. Ctrl/Alt/Windows chords never activate or move
/// focus: they belong to the window/system shortcuts.</item>
/// <item>Mouse clicks deliberately do not steal keyboard focus, so
/// clicking a tool/color while inline text editing is open does not
/// commit the text through a focus change; the click fires on release
/// inside the control, and dragging off and back on re-arms it.</item>
/// <item>The automation peer reports ControlType.Button with Invoke
/// (and Toggle for tool/color-style controls), so screen readers and
/// voice control can activate them, not just read their names.</item>
/// <item>Becoming disabled while keyboard-focused (Undo after the last
/// undo) moves focus to a neighbour instead of dropping it nowhere,
/// where the next Enter would confirm the whole image.</item>
/// </list>
/// </summary>
public abstract class ToolbarControlBase : Border
{
    private bool _mousePressArmed;
    private bool _pressedVisual;
    private bool _hover;
    private bool _keyboardFocused;
    private bool _spacePressed;

    protected ToolbarControlBase()
    {
        Cursor = Cursors.Hand;
        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, true);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Continue);
        IsEnabledChanged += OnIsEnabledChanged;
    }

    public event EventHandler? Click;

    /// <summary>Shift+Enter activation (the aspect chip's custom-ratio prompt).</summary>
    public event EventHandler? SecondaryClick;

    /// <summary>True for controls with an on/off or selected state (tools, colors, widths).</summary>
    public bool IsToggle { get; set; }

    private bool _isChecked;

    /// <summary>Selected/on state reported to automation when <see cref="IsToggle"/>.</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
            {
                return;
            }

            _isChecked = value;

            // Screen readers only re-read the toggle state when told it
            // changed; without this, selecting a tool/color by keyboard
            // announced nothing.
            if (IsToggle)
            {
                UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
                    TogglePatternIdentifiers.ToggleStateProperty,
                    value ? ToggleState.Off : ToggleState.On,
                    value ? ToggleState.On : ToggleState.Off);
            }
        }
    }

    /// <summary>Whether the tooltip doubles as the automation name.</summary>
    protected bool SyncNameFromToolTip { get; set; } = true;

    protected bool IsPressedVisual => _pressedVisual;

    protected bool IsHovered => _hover;

    protected bool IsKeyboardFocusedVisual => _keyboardFocused;

    /// <summary>Raises <see cref="Click"/> (mouse release, Enter, Space release, automation Invoke).</summary>
    internal void RaiseClick()
    {
        if (IsEnabled)
        {
            Click?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void RaiseSecondaryClick()
    {
        if (IsEnabled)
        {
            SecondaryClick?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Repaints the control chrome for the current state.</summary>
    protected abstract void UpdateChrome();

    protected override AutomationPeer OnCreateAutomationPeer() => new ToolbarControlAutomationPeer(this);

    /// <summary>
    /// Keeps the screen-reader name in sync with the tooltip, including
    /// dynamic tooltips (mosaic effect, scroll stop, GIF state). Chips
    /// opt out via <see cref="SyncNameFromToolTip"/>: their names are
    /// more descriptive than their tooltips (a color chip's tooltip is
    /// just the hex). This used to be a
    /// <c>DependencyPropertyDescriptor.AddValueChanged</c> subscription,
    /// which roots every control for the process lifetime — and the
    /// color row is rebuilt (new chips) on every recent-color refresh.
    /// </summary>
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ToolTipProperty && SyncNameFromToolTip)
        {
            AutomationProperties.SetName(
                this,
                ToolTip is string name && !string.IsNullOrWhiteSpace(name) ? name : string.Empty);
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
        _spacePressed = false;

        // A mouse press in flight keeps its pressed visual (and its
        // release click): clearing it here made the release a no-op
        // when focus moved mid-press.
        if (!_mousePressArmed)
        {
            _pressedVisual = false;
        }

        UpdateChrome();
        base.OnLostKeyboardFocus(e);
    }

    private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled)
        {
            // Disarm any in-flight press: a Space/mouse press that
            // started while enabled must not fire on release after a
            // disable/re-enable cycle in between.
            _spacePressed = false;
            _mousePressArmed = false;
            _pressedVisual = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }

        if (!IsEnabled && IsKeyboardFocused)
        {
            // Focus must land somewhere deliberate: left nowhere, the
            // window-level Enter/arrow shortcuts take over and a second
            // Enter (meant for this button) confirms the image.
            if (!MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)))
            {
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            }
        }

        UpdateChrome();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!IsEnabled)
        {
            base.OnKeyDown(e);
            return;
        }

        // Ctrl/Alt/Windows chords belong to the window/system
        // shortcuts (Ctrl+Enter commits text / confirms, Ctrl+arrows
        // nudge): they must not also activate or focus-move this
        // control. Shift is the only modifier with a local meaning
        // (Shift+Enter secondary activation).
        bool chord = (Keyboard.Modifiers
            & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;
        switch (e.Key)
        {
            case Key.Enter when !chord
                && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift
                && SecondaryClick != null:
                if (!e.IsRepeat)
                {
                    RaiseSecondaryClick();
                }

                e.Handled = true;
                return;
            case Key.Enter when !chord
                && (Keyboard.Modifiers & ModifierKeys.Shift) == 0:
                // No auto-repeat: holding Enter on a cycling/toggle
                // control (aspect ratio, mosaic effect, text
                // background) flipped it at key-repeat rate.
                if (!e.IsRepeat)
                {
                    RaiseClick();
                }

                e.Handled = true;
                return;
            case Key.Space when !chord:
                // Activate on release like a native button. A repeat
                // KeyDown must not arm a press the user never started
                // on this control (e.g. Space held to dismiss the help
                // panel, whose repeats then landed on the restored
                // toolbar button and re-opened help on release).
                if (!e.IsRepeat)
                {
                    _spacePressed = true;
                    _pressedVisual = true;
                    UpdateChrome();
                }

                e.Handled = true;
                return;
            case Key.Left when !chord:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Left));
                e.Handled = true;
                return;
            case Key.Right when !chord:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Right));
                e.Handled = true;
                return;
            case Key.Up when !chord:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Up));
                e.Handled = true;
                return;
            case Key.Down when !chord:
                MoveFocus(new TraversalRequest(FocusNavigationDirection.Down));
                e.Handled = true;
                return;
            default:
                base.OnKeyDown(e);
                return;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Space && _spacePressed)
        {
            _spacePressed = false;
            _pressedVisual = false;
            UpdateChrome();
            e.Handled = true;
            RaiseClick();
            return;
        }

        base.OnKeyUp(e);
    }

    /// <summary>
    /// Mouse press is handled in the tunnel phase and marked handled so
    /// WPF does not move keyboard focus to this control: focus stays
    /// where it was (inline text editor, canvas), and only Tab /
    /// arrow-key navigation focuses toolbar controls. The bubble-phase
    /// handler below keeps the same press logic for directly raised
    /// events. Disabled controls swallow the press too — letting it
    /// fall through would move focus off the inline text editor and
    /// commit it when the user clicked a greyed-out Undo.
    /// </summary>
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsEnabled)
        {
            _mousePressArmed = true;
            _pressedVisual = true;
            UpdateChrome();
            CaptureMouse();
        }

        e.Handled = true;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        _hover = true;
        if (_mousePressArmed && e.LeftButton == MouseButtonState.Pressed)
        {
            _pressedVisual = true;
        }

        UpdateChrome();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = false;

        // Keep the pressed visual while Space is held: it is the
        // keyboard press showing, not the mouse one.
        if (!_spacePressed)
        {
            _pressedVisual = false;
        }

        UpdateChrome();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // With mouse capture, enter/leave alone do not reliably track
        // the pointer crossing the bounds; the pressed visual (and the
        // release click) follow the actual position.
        if (_mousePressArmed)
        {
            bool pressed = _spacePressed || IsPointerInside(e.GetPosition(this));
            if (pressed != _pressedVisual)
            {
                _pressedVisual = pressed;
                UpdateChrome();
            }
        }

        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsEnabled && !_mousePressArmed)
        {
            _mousePressArmed = true;
            _pressedVisual = true;
            UpdateChrome();
            CaptureMouse();
        }

        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        // Click on release, never on press. A click handler may open a
        // modal dialog (e.g. the "translation engine not configured"
        // warning); when Click ran from the mouse-down event the
        // physical mouse-up was consumed by that dialog, so this
        // method never ran and the CaptureMouse() that followed the
        // handler stuck forever — every later click anywhere was
        // routed back to this control.
        bool shouldClick = _mousePressArmed && _pressedVisual && IsEnabled;
        if (shouldClick && ActualWidth > 0 && ActualHeight > 0)
        {
            shouldClick = IsPointerInside(e.GetPosition(this));
        }

        _mousePressArmed = false;
        _pressedVisual = false;
        ReleaseMouseCapture();
        UpdateChrome();
        if (shouldClick)
        {
            RaiseClick();
        }

        e.Handled = true;
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _mousePressArmed = false;
        if (!_spacePressed)
        {
            _pressedVisual = false;
        }

        UpdateChrome();
        base.OnLostMouseCapture(e);
    }

    private bool IsPointerInside(Point position)
    {
        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = ActualHeight > 0 ? ActualHeight : Height;
        return position.X >= 0 && position.Y >= 0
            && position.X <= width && position.Y <= height;
    }

    /// <summary>Button automation peer with Invoke (+ Toggle for toggle controls).</summary>
    private sealed class ToolbarControlAutomationPeer : FrameworkElementAutomationPeer, IInvokeProvider, IToggleProvider
    {
        private readonly ToolbarControlBase _owner;

        internal ToolbarControlAutomationPeer(ToolbarControlBase owner)
            : base(owner)
        {
            _owner = owner;
        }

        public ToggleState ToggleState => _owner.IsChecked ? ToggleState.On : ToggleState.Off;

        protected override AutomationControlType GetAutomationControlTypeCore()
            => AutomationControlType.Button;

        protected override string GetClassNameCore() => _owner.GetType().Name;

        public override object? GetPattern(PatternInterface patternInterface)
            => patternInterface switch
            {
                PatternInterface.Invoke => this,
                PatternInterface.Toggle when _owner.IsToggle => this,
                _ => base.GetPattern(patternInterface),
            };

        public void Invoke()
        {
            // Like the stock Button peer: invoking a disabled control
            // is an error the caller hears about, not a silent no-op
            // (a screen-reader user invoking greyed-out Undo otherwise
            // gets no feedback at all).
            if (!_owner.IsEnabled)
            {
                throw new ElementNotEnabledException();
            }

            _owner.RaiseClick();
        }

        public void Toggle() => Invoke();
    }
}
