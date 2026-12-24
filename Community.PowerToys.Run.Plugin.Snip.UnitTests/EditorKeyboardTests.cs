// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-6 editor keyboard work: inline text editing must own the
/// keyboard (Enter commits the text, Esc cancels the edit, Delete and
/// Ctrl+C/Z/Y/S never reach whole-image actions), the new tool/color/
/// action shortcuts must not collide with the historical ones, text
/// font-size stepping is preset-based, and toolbar buttons are
/// focusable, named for screen readers, and keyboard-activatable.
/// </summary>
[TestClass]
public class EditorKeyboardTests
{
    [TestMethod]
    public void InlineEditingEnterCommitsAndEscCancels()
    {
        Assert.AreEqual(
            EditorKeyGate.CommitInlineText,
            EditorShortcuts.GateFor(Key.Enter, ModifierKeys.None, isInlineTextEditing: true, focusIsTextBox: true));
        Assert.AreEqual(
            EditorKeyGate.CancelInlineText,
            EditorShortcuts.GateFor(Key.Escape, ModifierKeys.None, isInlineTextEditing: true, focusIsTextBox: true));

        // Shift+Enter is a newline inside the editor, not a commit.
        Assert.AreEqual(
            EditorKeyGate.SuppressWindowShortcuts,
            EditorShortcuts.GateFor(Key.Enter, ModifierKeys.Shift, isInlineTextEditing: true, focusIsTextBox: true));
    }

    [TestMethod]
    public void InlineEditingSuppressesWholeImageShortcuts()
    {
        foreach (var (key, modifiers) in new[]
        {
            (Key.Delete, ModifierKeys.None),
            (Key.C, ModifierKeys.Control),
            (Key.Z, ModifierKeys.Control),
            (Key.Y, ModifierKeys.Control),
            (Key.S, ModifierKeys.Control),
            (Key.R, ModifierKeys.None),
            (Key.D7, ModifierKeys.None),
            (Key.O, ModifierKeys.None),
            (Key.Left, ModifierKeys.None),
        })
        {
            Assert.AreEqual(
                EditorKeyGate.SuppressWindowShortcuts,
                EditorShortcuts.GateFor(key, modifiers, isInlineTextEditing: true, focusIsTextBox: true),
                $"{modifiers}+{key} must belong to the text box while editing");
        }

        // Editing state alone (focus briefly elsewhere, e.g. toolbar click)
        // still gates; a focused text box alone gates too.
        Assert.AreEqual(
            EditorKeyGate.SuppressWindowShortcuts,
            EditorShortcuts.GateFor(Key.Delete, ModifierKeys.None, isInlineTextEditing: true, focusIsTextBox: false));
        Assert.AreEqual(
            EditorKeyGate.SuppressWindowShortcuts,
            EditorShortcuts.GateFor(Key.Delete, ModifierKeys.None, isInlineTextEditing: false, focusIsTextBox: true));
    }

    [TestMethod]
    public void NotEditingKeepsHistoricalShortcuts()
    {
        foreach (var key in new[] { Key.Enter, Key.Escape, Key.Delete, Key.C, Key.Z, Key.R })
        {
            Assert.AreEqual(
                EditorKeyGate.HandleNormally,
                EditorShortcuts.GateFor(key, ModifierKeys.None, isInlineTextEditing: false, focusIsTextBox: false));
        }
    }

    [TestMethod]
    public void DigitKeysPickToolsInToolbarOrder()
    {
        var keys = new[]
        {
            Key.D1, Key.D2, Key.D3, Key.D4, Key.D5,
            Key.D6, Key.D7, Key.D8, Key.D9, Key.D0,
        };
        var expected = new[]
        {
            ToolIds.Select, ToolIds.Rect, ToolIds.Ellipse, ToolIds.Arrow, ToolIds.Line,
            ToolIds.Pen, ToolIds.Text, ToolIds.Highlight, ToolIds.Step, ToolIds.Mosaic,
        };
        for (int i = 0; i < keys.Length; i++)
        {
            var shortcut = EditorShortcuts.Resolve(keys[i], ModifierKeys.None);
            Assert.AreEqual(EditorShortcutKind.Tool, shortcut.Kind, keys[i].ToString());
            Assert.AreEqual(expected[i], shortcut.ToolId, keys[i].ToString());
        }
    }

    [TestMethod]
    public void ShiftDigitsPickColorsAndCustomPicker()
    {
        for (int i = 0; i < EditorShortcuts.PaletteColorCount; i++)
        {
            var shortcut = EditorShortcuts.Resolve(Key.D1 + i, ModifierKeys.Shift);
            Assert.AreEqual(EditorShortcutKind.Color, shortcut.Kind);
            Assert.AreEqual(i, shortcut.ColorIndex);
        }

        Assert.AreEqual(
            EditorShortcutKind.CustomColor,
            EditorShortcuts.Resolve(Key.D8, ModifierKeys.Shift).Kind);
        Assert.AreEqual(
            EditorShortcutKind.None,
            EditorShortcuts.Resolve(Key.D9, ModifierKeys.Shift).Kind);
    }

    [TestMethod]
    public void ActionShortcutsResolve()
    {
        Assert.AreEqual(EditorShortcutKind.ExtractText, EditorShortcuts.Resolve(Key.O, ModifierKeys.None).Kind);
        Assert.AreEqual(EditorShortcutKind.ScanQr, EditorShortcuts.Resolve(Key.Q, ModifierKeys.None).Kind);
        Assert.AreEqual(EditorShortcutKind.TranslateImage, EditorShortcuts.Resolve(Key.T, ModifierKeys.None).Kind);
        Assert.AreEqual(EditorShortcutKind.Pin, EditorShortcuts.Resolve(Key.P, ModifierKeys.None).Kind);
        Assert.AreEqual(EditorShortcutKind.ScrollCapture, EditorShortcuts.Resolve(Key.G, ModifierKeys.None).Kind);
        Assert.AreEqual(EditorShortcutKind.ScrollUpCapture, EditorShortcuts.Resolve(Key.G, ModifierKeys.Shift).Kind);
        Assert.AreEqual(EditorShortcutKind.RecordGif, EditorShortcuts.Resolve(Key.R, ModifierKeys.Shift).Kind);
        Assert.AreEqual(EditorShortcutKind.ToggleTextBackground, EditorShortcuts.Resolve(Key.T, ModifierKeys.Shift).Kind);
        Assert.AreEqual(EditorShortcutKind.Help, EditorShortcuts.Resolve(Key.F1, ModifierKeys.None).Kind);
        Assert.AreEqual(EditorShortcutKind.Help, EditorShortcuts.Resolve(Key.OemQuestion, ModifierKeys.Shift).Kind);
        Assert.AreEqual(
            EditorShortcutKind.StrokeWidthPrevious,
            EditorShortcuts.Resolve(Key.OemOpenBrackets, ModifierKeys.None).Kind);
        Assert.AreEqual(
            EditorShortcutKind.StrokeWidthNext,
            EditorShortcuts.Resolve(Key.OemCloseBrackets, ModifierKeys.None).Kind);
        Assert.AreEqual(
            EditorShortcutKind.FontSizeLarger,
            EditorShortcuts.Resolve(Key.OemPlus, ModifierKeys.Control).Kind);
        Assert.AreEqual(
            EditorShortcutKind.FontSizeSmaller,
            EditorShortcuts.Resolve(Key.OemMinus, ModifierKeys.Control).Kind);
    }

    [TestMethod]
    public void NewShortcutsDoNotClaimHistoricalKeys()
    {
        // Historical editor keys handled by the window itself: Esc, Enter,
        // Delete, arrows, R (aspect), C / Shift+C (magnifier color),
        // Ctrl+Z/Y/C/S, Tab/Ctrl (sub-element snap), Shift (drag 1:1).
        foreach (var (key, modifiers) in new[]
        {
            (Key.Escape, ModifierKeys.None),
            (Key.Enter, ModifierKeys.None),
            (Key.Delete, ModifierKeys.None),
            (Key.Left, ModifierKeys.None),
            (Key.R, ModifierKeys.None),
            (Key.C, ModifierKeys.None),
            (Key.C, ModifierKeys.Shift),
            (Key.Z, ModifierKeys.Control),
            (Key.Y, ModifierKeys.Control),
            (Key.C, ModifierKeys.Control),
            (Key.S, ModifierKeys.Control),
            (Key.Tab, ModifierKeys.None),
            (Key.O, ModifierKeys.Alt),
            (Key.O, ModifierKeys.Control),
        })
        {
            Assert.AreEqual(
                EditorShortcutKind.None,
                EditorShortcuts.Resolve(key, modifiers).Kind,
                $"{modifiers}+{key} is a historical shortcut and must stay unclaimed");
        }
    }

    [TestMethod]
    public void FontSizeStepsThroughPresetsAndClamps()
    {
        Assert.AreEqual(24, TextFontSizes.Step(20, 1));
        Assert.AreEqual(16, TextFontSizes.Step(20, -1));
        Assert.AreEqual(20, TextFontSizes.Step(20, 0));

        // Between presets (resize-handle drag): step to the next preset.
        Assert.AreEqual(24, TextFontSizes.Step(23, 1));
        Assert.AreEqual(20, TextFontSizes.Step(23, -1));

        // Ends clamp instead of wrapping.
        Assert.AreEqual(64, TextFontSizes.Step(64, 1));
        Assert.AreEqual(12, TextFontSizes.Step(12, -1));
        Assert.AreEqual(32, TextFontSizes.Step(20, 2));
        Assert.AreEqual(12, TextFontSizes.Step(20, -5));
    }

    [TestMethod]
    public void FontSizeClampHandlesInvalidInput()
    {
        Assert.AreEqual(TextFontSizes.Min, TextFontSizes.Clamp(1));
        Assert.AreEqual(TextFontSizes.Max, TextFontSizes.Clamp(500));
        Assert.AreEqual(TextFontSizes.Default, TextFontSizes.Clamp(double.NaN));
        Assert.AreEqual(TextFontSizes.Default, TextFontSizes.Clamp(double.PositiveInfinity));
    }

    [TestMethod]
    public void MultiLineTextBoundsGrowWithLinesAndFontSize()
    {
        RunOnSta(() =>
        {
            var single = Text("hello", 20);
            var multi = Text("hello\nworld\nagain", 20);
            var larger = Text("hello", 40);

            Assert.IsTrue(
                AnnotationEditor.GetBounds(multi).Height > AnnotationEditor.GetBounds(single).Height * 2,
                "three lines must be roughly three times the single-line height");
            Assert.IsTrue(
                AnnotationEditor.GetBounds(larger).Height > AnnotationEditor.GetBounds(single).Height,
                "a larger stored FontSize must render larger bounds (export uses the same size)");
        });
    }

    [TestMethod]
    public void ToolbarButtonIsFocusableNamedAndKeyboardActivatable()
    {
        RunOnSta(() =>
        {
            var button = new ToolbarButton { ToolTip = "Rectangle (2)" };
            Assert.IsTrue(button.Focusable);
            Assert.IsTrue(KeyboardNavigation.GetIsTabStop(button));
            Assert.AreEqual("Rectangle (2)", AutomationProperties.GetName(button));

            // Dynamic tooltips (mosaic effect / scroll stop) rename too.
            button.ToolTip = "Mosaic (0) · Gaussian blur";
            Assert.AreEqual("Mosaic (0) · Gaussian blur", AutomationProperties.GetName(button));

            int clicks = 0;
            button.Click += (_, _) => clicks++;
            using var source = new System.Windows.Interop.HwndSource(
                new System.Windows.Interop.HwndSourceParameters("EditorKeyboardTests"));
            button.RaiseEvent(new KeyEventArgs(
                Keyboard.PrimaryDevice,
                source,
                Environment.TickCount,
                Key.Enter)
            {
                RoutedEvent = UIElement.KeyDownEvent,
            });
            Assert.AreEqual(1, clicks, "Enter must activate a focused toolbar button");
        });
    }

    [TestMethod]
    public void CanvasFontSizeRestylesSelectedTextUndoably()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas { ActiveTool = ToolIds.Select };
            canvas.Add(Text("hello", 20));
            canvas.Select(0);

            Assert.AreEqual(24, canvas.AdjustFontSize(1));
            Assert.AreEqual(24, ((TextAnnotation)canvas.Items[0]).FontSize);
            Assert.AreEqual(24, canvas.CurrentFontSize);

            Assert.IsTrue(canvas.Undo());
            Assert.AreEqual(20, ((TextAnnotation)canvas.Items[0]).FontSize);
        });
    }

    private static TextAnnotation Text(string text, double fontSize) => new()
    {
        Kind = AnnotationKind.Text,
        Stroke = Colors.Red,
        StrokeWidth = 0,
        Text = text,
        Origin = new Point(10, 10),
        FontSize = fontSize,
    };

    private static void RunOnSta(Action action)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        // Background: a Join timeout must fail the test, not keep the
        // test host alive on a wedged foreground STA thread.
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        if (failure != null)
        {
            throw failure;
        }
    }
}
