// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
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
/// Round-8 audit of the round-7 editor work: modifier/repeat strictness
/// on the keyboard paths, chip automation patterns, stroke-width
/// stepping magnitude, text edge-handle resizing, and live restyle of
/// the inline editor.
/// </summary>
[TestClass]
public class EditorRound8Tests
{
    [TestMethod]
    public void OnlyPlainEscCancelsInlineText()
    {
        Assert.AreEqual(
            EditorKeyGate.CancelInlineText,
            EditorShortcuts.GateFor(Key.Escape, ModifierKeys.None, isInlineTextEditing: true, focusIsTextBox: true));

        // Ctrl+Esc is the Start menu, Alt+Esc switches windows: neither
        // may also discard the edit.
        foreach (var modifiers in new[]
        {
            ModifierKeys.Control,
            ModifierKeys.Alt,
            ModifierKeys.Shift,
            ModifierKeys.Windows,
        })
        {
            Assert.AreEqual(
                EditorKeyGate.SuppressWindowShortcuts,
                EditorShortcuts.GateFor(Key.Escape, modifiers, isInlineTextEditing: true, focusIsTextBox: true),
                $"{modifiers}+Esc must not cancel the edit");
        }
    }

    [TestMethod]
    public void StrokeWidthCycleHonorsStepMagnitude()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest());
            double start = toolbar.CurrentStrokeWidth;

            // 9 steps over 4 presets lands one preset on, not back at
            // the start (the loop used to cap at 2×presets = 8).
            toolbar.CycleStrokeWidth(9);
            Assert.AreNotEqual(start, toolbar.CurrentStrokeWidth);

            toolbar.CycleStrokeWidth(-9);
            Assert.AreEqual(start, toolbar.CurrentStrokeWidth, 0.001);
        });
    }

    [TestMethod]
    public void AspectAndCustomColorChipsAreNotToggles()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest());
            var chips = new List<ToolbarChip>();
            CollectChips(toolbar, chips);
            Assert.IsTrue(chips.Count >= 10);

            int nonToggle = 0;
            foreach (var chip in chips)
            {
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(chip);
                Assert.IsNotNull(peer.GetPattern(PatternInterface.Invoke));
                if (peer.GetPattern(PatternInterface.Toggle) == null)
                {
                    nonToggle++;
                    // The aspect chip cycles ratios; it must be one of
                    // the plain buttons, not a toggle.
                    if (toolbar.IsAspectChipSource(chip))
                    {
                        Assert.IsFalse(chip.IsToggle);
                    }
                }
            }

            // Exactly the aspect chip and the custom-color chip are
            // plain buttons; color/width/text-background keep Toggle.
            Assert.AreEqual(2, nonToggle);
        });
    }

    [TestMethod]
    public void DisabledControlInvokeThrowsAndToggleStateReports()
    {
        RunOnSta(() =>
        {
            var button = new ToolbarButton { ToolTip = "Undo", IsEnabled = false };
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button);
            var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
            Assert.ThrowsExactly<ElementNotEnabledException>(() => invoke.Invoke());

            var chip = new ToolbarChip { IsChecked = true };
            var chipPeer = FrameworkElementAutomationPeer.CreatePeerForElement(chip);
            var toggle = (IToggleProvider)chipPeer.GetPattern(PatternInterface.Toggle);
            Assert.AreEqual(ToggleState.On, toggle.ToggleState);
            chip.IsChecked = false;
            Assert.AreEqual(ToggleState.Off, toggle.ToggleState);
        });
    }

    [TestMethod]
    public void ToolTipSyncsButtonNameButNotChipName()
    {
        RunOnSta(() =>
        {
            var button = new ToolbarButton();
            button.ToolTip = "Rectangle (2)";
            Assert.AreEqual("Rectangle (2)", AutomationProperties.GetName(button));
            button.ToolTip = null;
            Assert.AreEqual(string.Empty, AutomationProperties.GetName(button));

            // Chips carry descriptive names; the hex tooltip must not
            // overwrite them.
            var chip = new ToolbarChip();
            AutomationProperties.SetName(chip, "Color #EE204D (Shift+1)");
            chip.ToolTip = "#EE204D";
            Assert.AreEqual("Color #EE204D (Shift+1)", AutomationProperties.GetName(chip));
        });
    }

    [TestMethod]
    public void TextEdgeHandlesScaleFromTheirOwnAxis()
    {
        RunOnSta(() =>
        {
            var text = Text("hello", 20);
            var bounds = AnnotationEditor.GetBounds(text);

            // Right/Bottom outward drags grow the font (they used to do
            // nothing: the unchanged axis pinned the scale at 1) and
            // keep the top-left origin anchored.
            var right = (TextAnnotation)AnnotationEditor.ApplyHandle(
                text,
                AnnotationEditor.HandleKind.Right,
                new Point(bounds.Right + (bounds.Width / 2), bounds.Y),
                bounds);
            Assert.IsTrue(right.FontSize > text.FontSize, $"Right drag must grow, got {right.FontSize}");
            Assert.AreEqual(text.Origin, right.Origin);

            var bottom = (TextAnnotation)AnnotationEditor.ApplyHandle(
                text,
                AnnotationEditor.HandleKind.Bottom,
                new Point(bounds.X, bounds.Bottom + (bounds.Height / 2)),
                bounds);
            Assert.IsTrue(bottom.FontSize > text.FontSize, $"Bottom drag must grow, got {bottom.FontSize}");
            Assert.AreEqual(text.Origin, bottom.Origin);

            // Left/Top outward drags grow too (they used to only move
            // the text) and keep the opposite edge anchored.
            var left = (TextAnnotation)AnnotationEditor.ApplyHandle(
                text,
                AnnotationEditor.HandleKind.Left,
                new Point(bounds.Left - (bounds.Width / 2), bounds.Y),
                bounds);
            Assert.IsTrue(left.FontSize > text.FontSize, $"Left drag must grow, got {left.FontSize}");
            Assert.IsTrue(left.Origin.X < text.Origin.X);
            Assert.AreEqual(
                bounds.Right,
                AnnotationEditor.GetBounds(left).Right,
                6,
                "right edge stays anchored (within the fixed-padding approximation)");

            var top = (TextAnnotation)AnnotationEditor.ApplyHandle(
                text,
                AnnotationEditor.HandleKind.Top,
                new Point(bounds.X, bounds.Top - (bounds.Height / 2)),
                bounds);
            Assert.IsTrue(top.FontSize > text.FontSize, $"Top drag must grow, got {top.FontSize}");
            Assert.IsTrue(top.Origin.Y < text.Origin.Y);
            Assert.AreEqual(
                bounds.Bottom,
                AnnotationEditor.GetBounds(top).Bottom,
                6,
                "bottom edge stays anchored (within the fixed-padding approximation)");

            // The drag preview transform still lands exactly on the
            // committed origin for an edge handle.
            var dragTo = new Point(bounds.Left - (bounds.Width / 2), bounds.Y);
            Assert.IsTrue(AnnotationEditor.TryGetTextHandlePreview(
                text, AnnotationEditor.HandleKind.Left, dragTo, bounds,
                out double scale, out var offset, out _));
            Assert.AreEqual(left.FontSize / text.FontSize, scale, 1e-9);
            Assert.AreEqual(left.Origin.X, (scale * text.Origin.X) + offset.X, 1e-9);
            Assert.AreEqual(left.Origin.Y, (scale * text.Origin.Y) + offset.Y, 1e-9);
        });
    }

    [TestMethod]
    public void InlineEditorRestylesLiveWithFontAndBackground()
    {
        RunOnSta(() =>
        {
            var canvas = new AnnotationCanvas { ActiveTool = ToolIds.Text };
            var editor = new TextBox { Text = "hi", FontSize = 20 };
            SetPrivateField(canvas, "_inlineTextBox", editor);
            SetPrivateField(canvas, "_inlineBackgroundEnabled", true);

            // A font-size change must resize the open editor, not only
            // the toolbar display.
            canvas.CurrentFontSize = 32;
            Assert.AreEqual(32, editor.FontSize);

            // Background color/opacity changes repaint the editor and
            // are what commit captures.
            canvas.TextBackgroundColor = Colors.Blue;
            canvas.TextBackgroundOpacity = 0.5;
            var brush = (SolidColorBrush)editor.Background;
            Assert.AreEqual(Colors.Blue.R, brush.Color.R);
            Assert.AreEqual(Colors.Blue.B, brush.Color.B);
            Assert.AreEqual(128, brush.Color.A, 1);

            // Opacity is clamped and non-finite values are ignored.
            canvas.TextBackgroundOpacity = 7;
            Assert.AreEqual(1, canvas.TextBackgroundOpacity);
            canvas.TextBackgroundOpacity = double.NaN;
            Assert.AreEqual(1, canvas.TextBackgroundOpacity);
        });
    }

    private static TextAnnotation Text(string text, double fontSize) => new()
    {
        Kind = AnnotationKind.Text,
        Stroke = Colors.Red,
        StrokeWidth = 0,
        Text = text,
        Origin = new Point(100, 100),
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

    [TestMethod]
    public void ToolbarSecondaryBarSwitchesContextByActiveTool()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest { InitialTool = ToolIds.Select });
            Assert.AreEqual(Visibility.Collapsed, toolbar.SecondaryBarVisibility);

            toolbar.SetActiveTool(ToolIds.Rect);
            Assert.AreEqual(ToolIds.Rect, toolbar.ActiveTool);
            Assert.AreEqual(Visibility.Visible, toolbar.SecondaryBarVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.WidthPanelVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.FontPanelVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.MosaicPanelVisibility);

            toolbar.SetActiveTool(ToolIds.Ellipse);
            Assert.AreEqual(ToolIds.Ellipse, toolbar.ActiveTool);
            Assert.AreEqual(Visibility.Visible, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.WidthPanelVisibility);

            toolbar.SetActiveTool(ToolIds.Highlight);
            Assert.AreEqual(ToolIds.Highlight, toolbar.ActiveTool);
            Assert.AreEqual(Visibility.Visible, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.WidthPanelVisibility);

            toolbar.SetActiveTool(ToolIds.Text);
            Assert.AreEqual(Visibility.Visible, toolbar.SecondaryBarVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.WidthPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.FontPanelVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.MosaicPanelVisibility);

            toolbar.SetActiveTool(ToolIds.Mosaic);
            Assert.AreEqual(Visibility.Visible, toolbar.SecondaryBarVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.ColorPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.WidthPanelVisibility);
            Assert.AreEqual(Visibility.Collapsed, toolbar.FontPanelVisibility);
            Assert.AreEqual(Visibility.Visible, toolbar.MosaicPanelVisibility);

            toolbar.SetActiveTool(ToolIds.Select);
            Assert.AreEqual(Visibility.Collapsed, toolbar.SecondaryBarVisibility);
        });
    }

    [TestMethod]
    public void ToolbarSetMosaicEffectUpdatesStateAndRaisesEvent()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest { InitialTool = ToolIds.Mosaic });
            var raised = new List<MosaicEffectKind>();
            toolbar.MosaicEffectChanged += (_, kind) => raised.Add(kind);

            toolbar.SetMosaicEffect(MosaicEffectKind.GaussianBlur);
            Assert.AreEqual(MosaicEffectKind.GaussianBlur, toolbar.CurrentMosaicEffect);

            toolbar.SetMosaicEffect(MosaicEffectKind.GaussianBlur);
            toolbar.SetMosaicEffect(MosaicEffectKind.SolidRedact);
            Assert.AreEqual(MosaicEffectKind.SolidRedact, toolbar.CurrentMosaicEffect);

            CollectionAssert.AreEqual(
                new[] { MosaicEffectKind.GaussianBlur, MosaicEffectKind.SolidRedact },
                raised);
        });
    }

    [TestMethod]
    public void SettingsWindowBuildsSixTabsAndInsertsTemplatePlaceholder()
    {
        RunOnSta(() =>
        {
            var window = new SnipSettingsWindow(new SnipSettings());
            try
            {
                Assert.AreEqual(6, window.PageCount);

                window.InsertTemplatePlaceholder("{date}");
                window.InsertTemplatePlaceholder("_{seq}");
                StringAssert.Contains(window.FileNameTemplateText, "{date}_{seq}");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
