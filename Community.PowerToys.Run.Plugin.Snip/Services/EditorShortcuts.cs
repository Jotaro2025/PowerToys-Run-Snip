// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows.Input;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Pure keyboard mapping for the annotation editor, extracted so the
/// inline-text gate and the shortcut table are unit-testable without a
/// live window. Historical keys keep their meaning and are handled by the
/// window itself (Esc, Enter, Delete, arrows, R = aspect ratio, C / Shift+C
/// = copy magnifier color, Ctrl+Z/Y/C/S, Shift-drag = 1:1, Tab/Ctrl =
/// sub-element snap); the keys mapped here were all previously unused in
/// the editor, so nothing conflicts:
/// digits 1–9/0 pick tools in toolbar order, Shift+1–7 pick palette
/// colors (Shift+8 = custom color), [ ] cycle stroke width,
/// Ctrl+= / Ctrl+- resize text, O/Q/T/P run OCR / QR scan / image
/// translate / pin, G / Shift+G scroll-capture down/up, Shift+R records
/// GIF, Shift+T toggles the text background, ? or F1 opens help.
/// </summary>
internal static class EditorShortcuts
{
    /// <summary>Tools in toolbar order, bound to keys 1–9 then 0.</summary>
    internal static readonly string[] ToolsInKeyOrder =
    [
        ToolIds.Select,
        ToolIds.Rect,
        ToolIds.Ellipse,
        ToolIds.Arrow,
        ToolIds.Line,
        ToolIds.Pen,
        ToolIds.Text,
        ToolIds.Highlight,
        ToolIds.Step,
        ToolIds.Mosaic,
    ];

    /// <summary>Number of preset palette colors bound to Shift+1… (Shift+8 opens the picker).</summary>
    internal const int PaletteColorCount = 7;

    /// <summary>
    /// Decides whether a key belongs to the inline text editor instead of
    /// the whole image. Shift+Enter is a newline inside the editor, so it
    /// is suppressed at the window level and inserted by the text box;
    /// plain Enter and Ctrl+Enter (the commit chord users bring from
    /// other multi-line editors) commit. Alt/Windows+Enter stay with the
    /// system/text box instead of committing, and only a plain Esc
    /// cancels: Ctrl+Esc is the Windows Start menu and Alt+Esc switches
    /// windows, so neither may also discard the edit behind them.
    /// </summary>
    internal static EditorKeyGate GateFor(Key key, ModifierKeys modifiers, bool isInlineTextEditing, bool focusIsTextBox)
    {
        if (!isInlineTextEditing && !focusIsTextBox)
        {
            return EditorKeyGate.HandleNormally;
        }

        if (isInlineTextEditing && key == Key.Enter
            && (modifiers & (ModifierKeys.Shift | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            return EditorKeyGate.CommitInlineText;
        }

        if (isInlineTextEditing && key == Key.Escape && modifiers == ModifierKeys.None)
        {
            return EditorKeyGate.CancelInlineText;
        }

        return EditorKeyGate.SuppressWindowShortcuts;
    }

    /// <summary>Resolves a key press to an editor shortcut, or <see cref="EditorShortcutKind.None"/>.</summary>
    internal static EditorShortcut Resolve(Key key, ModifierKeys modifiers)
    {
        bool shift = (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool control = (modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool other = (modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0;
        if (other)
        {
            return default;
        }

        if (control)
        {
            // Shift is allowed here: on many layouts '+' itself needs Shift,
            // so Ctrl+Shift+= is how users actually press Ctrl+=.
            return key switch
            {
                Key.OemPlus or Key.Add => new EditorShortcut(EditorShortcutKind.FontSizeLarger),
                Key.OemMinus or Key.Subtract => new EditorShortcut(EditorShortcutKind.FontSizeSmaller),
                Key.R => new EditorShortcut(shift ? EditorShortcutKind.RotateCounterClockwise : EditorShortcutKind.RotateClockwise),
                Key.H => new EditorShortcut(shift ? EditorShortcutKind.FlipVertical : EditorShortcutKind.FlipHorizontal),
                _ => default,
            };
        }

        int digit = DigitIndex(key);
        if (digit >= 0)
        {
            if (!shift)
            {
                return digit < ToolsInKeyOrder.Length
                    ? new EditorShortcut(EditorShortcutKind.Tool, ToolsInKeyOrder[digit])
                    : default;
            }

            if (digit < PaletteColorCount)
            {
                return new EditorShortcut(EditorShortcutKind.Color, ColorIndex: digit);
            }

            return digit == PaletteColorCount
                ? new EditorShortcut(EditorShortcutKind.CustomColor)
                : default;
        }

        if (shift)
        {
            return key switch
            {
                Key.G => new EditorShortcut(EditorShortcutKind.ScrollUpCapture),
                Key.R => new EditorShortcut(EditorShortcutKind.RecordGif),
                Key.T => new EditorShortcut(EditorShortcutKind.ToggleTextBackground),
                Key.OemQuestion => new EditorShortcut(EditorShortcutKind.Help),
                Key.F1 => new EditorShortcut(EditorShortcutKind.Help),
                _ => default,
            };
        }

        return key switch
        {
            Key.OemOpenBrackets => new EditorShortcut(EditorShortcutKind.StrokeWidthPrevious),
            Key.OemCloseBrackets => new EditorShortcut(EditorShortcutKind.StrokeWidthNext),
            Key.O => new EditorShortcut(EditorShortcutKind.ExtractText),
            Key.Q => new EditorShortcut(EditorShortcutKind.ScanQr),
            Key.T => new EditorShortcut(EditorShortcutKind.TranslateImage),
            Key.P => new EditorShortcut(EditorShortcutKind.Pin),
            Key.G => new EditorShortcut(EditorShortcutKind.ScrollCapture),
            Key.F1 => new EditorShortcut(EditorShortcutKind.Help),
            _ => default,
        };
    }

    /// <summary>0-based index for keys 1–9,0 (and numpad equivalents); -1 for other keys.</summary>
    private static int DigitIndex(Key key) => key switch
    {
        Key.D1 or Key.NumPad1 => 0,
        Key.D2 or Key.NumPad2 => 1,
        Key.D3 or Key.NumPad3 => 2,
        Key.D4 or Key.NumPad4 => 3,
        Key.D5 or Key.NumPad5 => 4,
        Key.D6 or Key.NumPad6 => 5,
        Key.D7 or Key.NumPad7 => 6,
        Key.D8 or Key.NumPad8 => 7,
        Key.D9 or Key.NumPad9 => 8,
        Key.D0 or Key.NumPad0 => 9,
        _ => -1,
    };
}

/// <summary>What the overlay window should do with a key while text editing may be active.</summary>
internal enum EditorKeyGate
{
    /// <summary>Not editing text: the window's normal shortcuts apply.</summary>
    HandleNormally,

    /// <summary>Enter while editing inline text: commit the annotation, never confirm the image.</summary>
    CommitInlineText,

    /// <summary>Esc while editing inline text: cancel the edit, never cancel the session.</summary>
    CancelInlineText,

    /// <summary>
    /// Editing inline text (or focus is in a text box): the key belongs to the
    /// text box. Whole-image shortcuts (Delete, Ctrl+C/Z/Y/S, tool letters…)
    /// must not fire; the window handler returns without handling so the
    /// text box still receives the keystroke (caret move, copy, undo…).
    /// </summary>
    SuppressWindowShortcuts,
}

/// <summary>Editor actions reachable from the keyboard besides the historical shortcuts.</summary>
internal enum EditorShortcutKind
{
    None,
    Tool,
    Color,
    CustomColor,
    StrokeWidthPrevious,
    StrokeWidthNext,
    FontSizeSmaller,
    FontSizeLarger,
    ExtractText,
    ScanQr,
    TranslateImage,
    Pin,
    ScrollCapture,
    ScrollUpCapture,
    RecordGif,
    ToggleTextBackground,
    Help,
    RotateClockwise,
    RotateCounterClockwise,
    FlipHorizontal,
    FlipVertical,
}

/// <summary>A resolved keyboard shortcut; <see cref="ToolId"/>/<see cref="ColorIndex"/> carry the payload.</summary>
internal readonly record struct EditorShortcut(EditorShortcutKind Kind, string? ToolId = null, int ColorIndex = -1);
