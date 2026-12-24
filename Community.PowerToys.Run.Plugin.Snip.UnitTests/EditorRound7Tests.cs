// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-7 regression audit of the round-6 editor work: text keyboard
/// gate, multi-line text + font-size presets, toolbar keyboard/screen
/// reader support, and the custom aspect ratio.
/// </summary>
[TestClass]
public class EditorRound7Tests
{
    [TestMethod]
    public void CtrlEnterCommitsInlineTextAltEnterDoesNot()
    {
        Assert.AreEqual(
            EditorKeyGate.CommitInlineText,
            EditorShortcuts.GateFor(Key.Enter, ModifierKeys.Control, isInlineTextEditing: true, focusIsTextBox: true));
        Assert.AreEqual(
            EditorKeyGate.SuppressWindowShortcuts,
            EditorShortcuts.GateFor(Key.Enter, ModifierKeys.Alt, isInlineTextEditing: true, focusIsTextBox: true));
        Assert.AreEqual(
            EditorKeyGate.SuppressWindowShortcuts,
            EditorShortcuts.GateFor(
                Key.Enter,
                ModifierKeys.Control | ModifierKeys.Shift,
                isInlineTextEditing: true,
                focusIsTextBox: true),
            "Ctrl+Shift+Enter is still a newline chord, not a commit");
    }

    [TestMethod]
    public void ShiftF1AlsoOpensHelp()
    {
        Assert.AreEqual(
            EditorShortcutKind.Help,
            EditorShortcuts.Resolve(Key.F1, ModifierKeys.Shift).Kind);
    }

    [TestMethod]
    public void FontSizeStepBeyondPresetsNeverMovesBackwards()
    {
        // Handle-drag sizes outside the preset range: stepping outward
        // stays put instead of snapping to the end preset the other way.
        Assert.AreEqual(70, TextFontSizes.Step(70, 1), "A+ above the largest preset must not shrink");
        Assert.AreEqual(64, TextFontSizes.Step(70, -1));
        Assert.AreEqual(10, TextFontSizes.Step(10, -1), "A- below the smallest preset must not grow");
        Assert.AreEqual(12, TextFontSizes.Step(10, 1));
        Assert.AreEqual(96, TextFontSizes.Step(500, 1), "clamped to Max, then stays");
        Assert.AreEqual(8, TextFontSizes.Step(1, -1), "clamped to Min, then stays");

        // Extreme step counts land on the end preset, no overflow.
        Assert.AreEqual(64, TextFontSizes.Step(20, int.MaxValue));
        Assert.AreEqual(12, TextFontSizes.Step(20, int.MinValue));
    }

    [TestMethod]
    public void InlineTextNormalizationUnifiesLineBreaks()
    {
        Assert.AreEqual("a\nb", AnnotationCanvas.NormalizeInlineText("a\r\nb"));
        Assert.AreEqual("a\nb", AnnotationCanvas.NormalizeInlineText("a\rb"));
        Assert.AreEqual("a\n\nb", AnnotationCanvas.NormalizeInlineText("a\r\n\r\nb\r\n"));
        Assert.AreEqual("  a", AnnotationCanvas.NormalizeInlineText("  a  \n"));
        Assert.AreEqual(string.Empty, AnnotationCanvas.NormalizeInlineText(null));
        Assert.AreEqual(string.Empty, AnnotationCanvas.NormalizeInlineText(" \r\n "));
    }

    [TestMethod]
    public void CustomRatioAcceptsFullWidthInput()
    {
        Assert.IsTrue(SelectionGeometry.TryParseCustomRatio("２１：９", out double ratio, out string label));
        Assert.AreEqual(21.0 / 9.0, ratio, 0.0001);
        Assert.AreEqual("21:9", label);

        Assert.IsTrue(SelectionGeometry.TryParseCustomRatio("21／9", out ratio, out label));
        Assert.AreEqual(21.0 / 9.0, ratio, 0.0001);

        Assert.IsTrue(SelectionGeometry.TryParseCustomRatio("２．３９：１", out ratio, out label));
        Assert.AreEqual(2.39, ratio, 0.0001);
        Assert.AreEqual("2.39:1", label);
    }

    [TestMethod]
    public void CustomRatioLabelRoundTrips()
    {
        foreach (string input in new[] { "2.394:1", "0.004:0.004", "021:09", "1e1:9", "1920:1080" })
        {
            Assert.IsTrue(
                SelectionGeometry.TryParseCustomRatio(input, out double ratio, out string label),
                input);
            Assert.IsTrue(
                SelectionGeometry.TryParseCustomRatio(label, out double reparsed, out _),
                $"label '{label}' from '{input}' must parse again");
            Assert.AreEqual(ratio, reparsed, 0.000001, $"label '{label}' from '{input}' changed the ratio");
        }

        // Absurd sides fall back to a short normalized label that still parses.
        Assert.IsTrue(SelectionGeometry.TryParseCustomRatio("10000000:4761905", out double big, out string bigLabel));
        Assert.IsTrue(bigLabel.Length <= 15, bigLabel);
        Assert.IsTrue(SelectionGeometry.TryParseCustomRatio(bigLabel, out double bigReparsed, out _));
        Assert.AreEqual(big, bigReparsed, 0.001);
    }

    [TestMethod]
    public void NonFiniteRatioBehavesAsFree()
    {
        var bounds = new Rect(0, 0, 1920, 1080);
        var drag = SelectionGeometry.ConstrainDrag(
            new Point(100, 100), new Point(300, 250), double.NaN, bounds);
        Assert.AreEqual(new Rect(100, 100, 200, 150), drag);

        var resized = SelectionGeometry.Resize(
            new Rect(100, 100, 200, 100),
            SelectionResizeHandle.Right,
            50,
            0,
            double.PositiveInfinity,
            bounds);
        Assert.AreEqual(new Rect(100, 100, 250, 100), resized);
    }

    [TestMethod]
    public void NudgeAtExtremeRatioStaysInsideBounds()
    {
        // 10:1 lock, only 20 DIP of width left: the 5-DIP height floor
        // must not force the width back out to 50.
        var bounds = new Rect(0, 0, 120, 1080);
        var nudged = SelectionGeometry.Nudge(
            new Rect(100, 100, 50, 5), -1, 0, resize: true, 10.0, bounds);
        Assert.IsTrue(nudged.Right <= bounds.Right + 0.001, $"right edge {nudged.Right} past bounds");
        Assert.AreEqual(10.0, nudged.Width / nudged.Height, 0.001);

        var tall = SelectionGeometry.Nudge(
            new Rect(100, 100, 5, 50), 0, -1, resize: true, 0.1, new Rect(0, 0, 1920, 120));
        Assert.IsTrue(tall.Bottom <= 120.001, $"bottom edge {tall.Bottom} past bounds");
        Assert.AreEqual(0.1, tall.Width / tall.Height, 0.001);
    }

    [TestMethod]
    public void TextHandleResizeClampsFontSizeToPresetRange()
    {
        RunOnSta(() =>
        {
            var text = new TextAnnotation
            {
                Kind = AnnotationKind.Text,
                Stroke = Colors.Red,
                StrokeWidth = 0,
                Text = "hello",
                Origin = new Point(100, 100),
                FontSize = 64,
            };
            var bounds = AnnotationEditor.GetBounds(text);
            var grown = (TextAnnotation)AnnotationEditor.ApplyHandle(
                text,
                AnnotationEditor.HandleKind.BottomRight,
                new Point(bounds.Right + 2000, bounds.Bottom + 2000),
                bounds);
            Assert.IsTrue(
                grown.FontSize <= TextFontSizes.Max,
                $"repeated handle scaling must stay within the preset range, got {grown.FontSize}");

            // And again from the grown size (the unbounded-growth path).
            var bounds2 = AnnotationEditor.GetBounds(grown);
            var grown2 = (TextAnnotation)AnnotationEditor.ApplyHandle(
                grown,
                AnnotationEditor.HandleKind.BottomRight,
                new Point(bounds2.Right + 2000, bounds2.Bottom + 2000),
                bounds2);
            Assert.IsTrue(grown2.FontSize <= TextFontSizes.Max);
        });
    }

    [TestMethod]
    public void UndoRedoDeleteRefusedWhileInlineTextEditing()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas { ActiveTool = ToolIds.Select };
            canvas.Add(Text("hello", 20));
            canvas.Select(0);
            int undoDepth = canvas.UndoDepth;

            // Simulate the open inline editor over annotation 0.
            var editor = new TextBox { Text = "hello!" };
            SetPrivateField(canvas, "_inlineTextBox", editor);
            SetPrivateField(canvas, "_inlineTextIndex", 0);

            Assert.IsFalse(canvas.Undo(), "undo under the editor would corrupt its index");
            Assert.IsFalse(canvas.Redo());
            canvas.DeleteSelected();
            Assert.AreEqual(1, canvas.Items.Count, "the annotation being edited must survive");
            Assert.AreEqual(undoDepth, canvas.UndoDepth);

            // Recoloring during the edit restyles the editor, not the
            // annotation underneath (no extra undo step).
            canvas.CurrentStroke = Colors.Blue;
            Assert.AreEqual(Colors.Red, canvas.Items[0].Stroke);
            Assert.AreEqual(undoDepth, canvas.UndoDepth);
            Assert.AreEqual(
                Colors.Blue,
                ((SolidColorBrush)editor.Foreground).Color,
                "editor must preview the color that commit will capture");
        });
    }

    [TestMethod]
    public void UnchangedMultiLineCommitRecordsNoUndoStep()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas { ActiveTool = ToolIds.Select };
            canvas.Add(Text("a\nb", 20));
            canvas.Select(0);
            int undoDepth = canvas.UndoDepth;

            // The TextBox reports the same text with CRLF breaks.
            var editor = new TextBox
            {
                Text = "a\r\nb",
                FontSize = 20,
                Tag = new Point(10, 10),
            };
            SetPrivateField(canvas, "_inlineTextBox", editor);
            SetPrivateField(canvas, "_inlineTextIndex", 0);
            SetPrivateField(canvas, "_inlineStroke", Colors.Red);
            SetPrivateField(canvas, "_inlineBackgroundEnabled", false);

            canvas.CommitInlineText();

            Assert.AreEqual(undoDepth, canvas.UndoDepth, "unchanged commit must not add history");
            Assert.AreEqual("a\nb", ((TextAnnotation)canvas.Items[0]).Text);
        });
    }

    [TestMethod]
    public void ToolbarChipsAreFocusableNamedAndInvokable()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest { EnableGifRecording = false });
            Assert.IsFalse(toolbar.EnableGifRecording, "Shift+R gating reads this flag");

            var chips = new List<ToolbarChip>();
            CollectChips(toolbar, chips);
            Assert.IsTrue(chips.Count >= 10, $"expected color/width/aspect chips, found {chips.Count}");

            int aspectChips = 0;
            foreach (var chip in chips)
            {
                Assert.IsTrue(chip.Focusable, "every chip must be keyboard-reachable");
                Assert.IsTrue(KeyboardNavigation.GetIsTabStop(chip));
                Assert.IsFalse(
                    string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(chip)),
                    "every chip needs a screen-reader name");
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(chip);
                Assert.AreEqual(AutomationControlType.Button, peer.GetAutomationControlType());
                Assert.IsNotNull(peer.GetPattern(PatternInterface.Invoke), "chips must be UIA-invokable");
                if (toolbar.IsAspectChipSource(chip))
                {
                    aspectChips++;
                }
            }

            Assert.AreEqual(1, aspectChips, "exactly the aspect chip is exempt from right-click-cancel");
        });
    }

    [TestMethod]
    public void SpaceActivatesOnReleaseNotOnRepeatKeyDown()
    {
        RunOnSta(() =>
        {
            var button = new ToolbarButton { ToolTip = "Undo" };
            int clicks = 0;
            button.Click += (_, _) => clicks++;
            using var source = new System.Windows.Interop.HwndSource(
                new System.Windows.Interop.HwndSourceParameters("EditorRound7Tests"));

            RaiseKey(button, source, Key.Space, UIElement.KeyDownEvent);
            RaiseKey(button, source, Key.Space, UIElement.KeyDownEvent);
            Assert.AreEqual(0, clicks, "holding Space must not auto-repeat the action");

            RaiseKey(button, source, Key.Space, UIElement.KeyUpEvent);
            Assert.AreEqual(1, clicks);
        });
    }

    [TestMethod]
    public void ChipEnterClicks()
    {
        RunOnSta(() =>
        {
            var chip = new ToolbarChip();
            int clicks = 0;
            int secondary = 0;
            chip.Click += (_, _) => clicks++;
            chip.SecondaryClick += (_, _) => secondary++;
            using var source = new System.Windows.Interop.HwndSource(
                new System.Windows.Interop.HwndSourceParameters("EditorRound7Tests"));

            RaiseKey(chip, source, Key.Enter, UIElement.KeyDownEvent);
            Assert.AreEqual(1, clicks);
            Assert.AreEqual(0, secondary);
        });
    }

    [TestMethod]
    public void DisabledToolbarButtonSwallowsMousePress()
    {
        RunOnSta(() =>
        {
            var button = new ToolbarButton { IsEnabled = false };
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
            };
            button.RaiseEvent(args);
            Assert.IsTrue(
                args.Handled,
                "clicking a disabled button must not move focus off the inline text editor");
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

    private static void SetPrivateField(object target, string name, object value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field, name);
        field.SetValue(target, value);
    }

    private static void CollectChips(DependencyObject parent, List<ToolbarChip> chips)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ToolbarChip chip)
            {
                chips.Add(chip);
            }

            CollectChips(child, chips);
        }
    }

    private static void RaiseKey(
        UIElement target,
        System.Windows.Interop.HwndSource source,
        Key key,
        RoutedEvent routedEvent)
    {
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = routedEvent,
        });
    }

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
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        if (failure != null)
        {
            throw failure;
        }
    }
}
