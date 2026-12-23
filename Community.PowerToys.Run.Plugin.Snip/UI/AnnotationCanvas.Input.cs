// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class AnnotationCanvas
{
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);

        if (_inlineTextBox != null)
        {
            CommitInlineText();
            return;
        }

        if (ActiveTool == ToolIds.Select)
        {
            BeginSelectEdit(p);
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (ActiveTool == ToolIds.Text)
        {
            BeginInlineText(p, null, existingIndex: -1);
            e.Handled = true;
            return;
        }

        if (ActiveTool == ToolIds.Step)
        {
            int next = ComputeNextStepNumber(Items);
            Add(new StepAnnotation
            {
                Kind = AnnotationKind.Step,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Center = p,
                Number = next,
                Radius = Math.Max(12, (CurrentStrokeWidth * 3) + 8),
            });
            e.Handled = true;
            return;
        }

        _start = p;
        _dragging = true;
        if (ActiveTool == ToolIds.Pen)
        {
            _penPoints.Clear();
            InvalidateLivePenPrefix();
            _penPoints.Add(p);
            _penMinDistance = InitialPenMinDistance(CurrentStrokeWidth);
            _livePenPreview = new PenAnnotation
            {
                Kind = AnnotationKind.Pen,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,

                // The preview shares the mutable list: appending a point
                // is O(1) instead of an O(n) ToArray() per mouse move.
                // The committed annotation snapshots its own array.
                Points = _penPoints,
            };
            _livePreview = null;
        }
        else
        {
            _livePreview = CreateShapeAt(p, p);
        }

        CaptureMouse();
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    private void BeginSelectEdit(Point p)
    {
        if (SelectedIndex is int idx && idx >= 0 && idx < Items.Count)
        {
            var selected = Items[idx];
            var handle = AnnotationEditor.HitTestHandle(selected, p);
            if (handle is AnnotationEditor.HandleKind h && h != AnnotationEditor.HandleKind.Body)
            {
                _editHandle = h;
                _editStartPoint = p;
                _editCurrentPoint = p;
                _editSnapshot = selected;
                _editIndex = idx;
                _editStartBounds = AnnotationEditor.GetBounds(selected);
                _editDelta = default;
                ResetTextPreview();
                _dragging = true;
                return;
            }
        }

        var hit = AnnotationEditor.HitTestAnnotations(Items, p);
        if (hit >= 0)
        {
            SelectedIndex = hit;
            var now = DateTime.UtcNow;
            if (hit == _lastClickIndex && (now - _lastClickUtc).TotalMilliseconds < 450
                && Items[hit] is TextAnnotation text)
            {
                BeginInlineText(text.Origin, text.Text, hit);
                return;
            }

            _lastClickIndex = hit;
            _lastClickUtc = now;

            _editHandle = AnnotationEditor.HandleKind.Body;
            _editStartPoint = p;
            _editCurrentPoint = p;
            _editSnapshot = Items[hit];
            _editIndex = hit;
            _editStartBounds = AnnotationEditor.GetBounds(Items[hit]);
            _editDelta = default;
            ResetTextPreview();
            _dragging = true;
            InvalidateVisual();
            return;
        }

        SelectedIndex = null;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_dragging || !IsMouseCaptured)
        {
            return;
        }

        var p = e.GetPosition(this);

        if (_editSnapshot != null
            && _editIndex >= 0
            && _editIndex < Items.Count)
        {
            _editCurrentPoint = p;
            if (_editHandle == AnnotationEditor.HandleKind.Body && _editSnapshot is not MosaicAnnotation)
            {
                // Preview only: Items stays untouched until FinishDrag.
                _editDelta = p - _editStartPoint;
            }
            else if (_editHandle == AnnotationEditor.HandleKind.Body)
            {
                // Mosaic resamples live, but keep the delta current so
                // FinishDrag can recompute the commit from the snapshot.
                _editDelta = p - _editStartPoint;
                Items[_editIndex] = AnnotationEditor.Move(_editSnapshot, _editDelta);
            }
            else if (_editSnapshot is TextAnnotation text
                && _editHandle is AnnotationEditor.HandleKind textHandle
                && AnnotationEditor.TryGetTextHandlePreview(
                    text,
                    textHandle,
                    p,
                    _editStartBounds,
                    out double textScale,
                    out var textOffset,
                    out var textBounds))
            {
                // Preview only (scale + offset transform in RenderCore):
                // Items stays untouched until FinishDrag commits one
                // ApplyHandle, so the cached text layout survives the
                // whole drag instead of re-shaping per move.
                _editTextScale = textScale;
                _editTextOffset = textOffset;
                _editTextPreviewBounds = textBounds;
            }
            else if (_editHandle is AnnotationEditor.HandleKind handle)
            {
                Items[_editIndex] = AnnotationEditor.ApplyHandle(_editSnapshot, handle, p, _editStartBounds);
            }

            if (IsMosaicDragInteraction())
            {
                InvalidateMosaicPreview();
            }
            else
            {
                InvalidateVisual();
            }

            return;
        }

        if (_livePenPreview != null)
        {
            if (_penPoints.Count == 0
                || ShouldAcceptPenPoint(_penPoints[_penPoints.Count - 1], p, _penMinDistance))
            {
                if (_penPoints.Count >= MaxPenPoints)
                {
                    // Bound the stroke: halve the resolution and thin
                    // harder from here, instead of growing without limit
                    // (and instead of truncating the stroke at the cap).
                    DecimatePenPoints(_penPoints);
                    InvalidateLivePenPrefix();
                    _penMinDistance *= 1.5;
                }

                _penPoints.Add(p);
                if (_penPoints.Count >= 2)
                {
                    _livePreview = _livePenPreview;
                    InvalidateVisual();
                }
            }

            return;
        }

        if (_start is Point s)
        {
            _livePreview = CreateShapeAt(s, p);
            if (ActiveTool == ToolIds.Mosaic)
            {
                InvalidateMosaicPreview();
            }
            else
            {
                InvalidateVisual();
            }
        }

        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            // A select-tool click on empty space captured the mouse
            // without starting a drag; release it here or the capture
            // sticks and the toolbar stops receiving clicks.
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            return;
        }

        FinishDrag(commit: true, e.GetPosition(this));
        e.Handled = true;
        base.OnMouseLeftButtonUp(e);
    }

    /// <summary>
    /// Capture lost mid-drag (Alt+Tab, a system dialog, another element
    /// taking capture): roll the drag back instead of leaving it
    /// half-applied. A select edit restores its pre-drag snapshot (the
    /// live mutation never entered history, so undo stays consistent);
    /// a draw discards its preview. Without this, _dragging stayed true
    /// forever — later moves were ignored (no capture) yet Undo/Redo
    /// and the next drag's bookkeeping were corrupted by the stale state.
    /// </summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_dragging)
        {
            FinishDrag(commit: false, finalPoint: null);
        }

        base.OnLostMouseCapture(e);
    }

    /// <summary>
    /// Ends the in-flight drag exactly once. Drag state is cleared
    /// BEFORE ReleaseMouseCapture: releasing raises LostMouseCapture
    /// synchronously, and the rollback path must not fire for a normal
    /// mouse-up commit (it no-ops once _dragging is false).
    /// </summary>
    private void FinishDrag(bool commit, Point? finalPoint)
    {
        // Key off the drag state itself, not ActiveTool: the tool can be
        // switched from the keyboard while the mouse is still down.
        bool wasSelectEdit = _editSnapshot != null;
        _dragging = false;
        _lastMosaicInvalidateUtc = DateTime.MinValue;

        if (wasSelectEdit)
        {
            var snapshot = _editSnapshot;
            int editIndex = _editIndex;
            var editHandle = _editHandle;
            var editStartPoint = _editStartPoint;
            var editStartBounds = _editStartBounds;
            var editDelta = _editDelta;
            var editCurrentPoint = _editCurrentPoint;
            _editHandle = null;
            _editSnapshot = null;
            _editIndex = -1;
            _editDelta = default;
            ResetTextPreview();
            ReleaseMouseCapture();

            if (snapshot != null && editIndex >= 0 && editIndex < Items.Count)
            {
                if (commit)
                {
                    // Commit exactly once, at the release point: the
                    // last mouse-move can lag the mouse-up position, and
                    // both the body translation and handle resizes used
                    // to drop that final segment. Preview drags (body
                    // translation, text scale) never mutated Items; live
                    // drags (mosaic move, shape/endpoint resize) did —
                    // either way the result is recomputed from the
                    // snapshot, so one undoable modify covers the drag
                    // (no-op when it ended where it started).
                    Annotation final;
                    if (editHandle == AnnotationEditor.HandleKind.Body)
                    {
                        var delta = finalPoint is Point end
                            ? end - editStartPoint
                            : editDelta;
                        final = delta == default
                            ? snapshot
                            : AnnotationEditor.Move(snapshot, delta);
                    }
                    else if (editHandle is AnnotationEditor.HandleKind handle)
                    {
                        final = AnnotationEditor.ApplyHandle(
                            snapshot,
                            handle,
                            finalPoint ?? editCurrentPoint,
                            editStartBounds);
                    }
                    else
                    {
                        final = Items[editIndex];
                    }

                    Items[editIndex] = snapshot;
                    ModifyAt(editIndex, final);
                }
                else
                {
                    // Rollback: restore the pre-drag annotation; history
                    // was never touched by the live mutation/preview.
                    Items[editIndex] = snapshot;
                }
            }

            NotifyHistory();
            InvalidateVisual();
            return;
        }

        Annotation? committed = null;
        if (_livePenPreview != null)
        {
            // End the stroke at the release point even when it falls
            // inside the thinning threshold of the last kept point.
            if (commit
                && finalPoint is Point end
                && _penPoints.Count > 0
                && ShouldAcceptPenPoint(_penPoints[_penPoints.Count - 1], end, 0.01))
            {
                if (_penPoints.Count >= MaxPenPoints)
                {
                    DecimatePenPoints(_penPoints);
                    InvalidateLivePenPrefix();
                }

                _penPoints.Add(end);
            }

            if (commit && _penPoints.Count >= 2 && _livePenPreview != null)
            {
                // Snapshot: the preview shared the mutable list, the
                // committed annotation must own its points.
                committed = _livePenPreview with { Points = _penPoints.ToArray() };
            }
        }
        else if (commit)
        {
            committed = _livePreview;
        }

        _livePreview = null;
        _livePenPreview = null;
        _start = null;
        _penPoints.Clear();
        ReleaseMouseCapture();
        if (committed != null)
        {
            Add(committed);
        }

        InvalidateVisual();
    }

    /// <summary>Identity text-preview transform (drag begin/end).</summary>
    private void ResetTextPreview()
    {
        _editTextScale = 1;
        _editTextOffset = default;
        _editTextPreviewBounds = _editStartBounds;
    }

    /// <summary>
    /// Computes the next sequential step badge number as <c>Max(Number) + 1</c> so deleting
    /// an intermediate badge never produces duplicate step numbers.
    /// </summary>
    internal static int ComputeNextStepNumber(System.Collections.Generic.IEnumerable<Annotation> items)
    {
        int max = 0;
        if (items != null)
        {
            foreach (var item in items)
            {
                if (item is StepAnnotation step && step.Number > max)
                {
                    max = step.Number;
                }
            }
        }

        return max + 1;
    }

    /// <summary>
    /// Applies Shift orthogonal/equal-aspect constraints when drawing shapes:
    /// <list type="bullet">
    /// <item><description><c>rect</c> / <c>ellipse</c>: locks 1:1 square or circle using <c>max(|dx|, |dy|)</c>.</description></item>
    /// <item><description><c>line</c> / <c>arrow</c>: snaps angle to the nearest 45° increment (0°, 45°, 90°, 135°, 180°, …).</description></item>
    /// </list>
    /// </summary>
    internal static Point ConstrainShapeEndpoint(string toolId, Point start, Point end, bool shiftPressed)
    {
        if (!shiftPressed)
        {
            return end;
        }

        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        if (toolId is ToolIds.Rect or ToolIds.Ellipse)
        {
            double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            double sx = dx >= 0 ? 1.0 : -1.0;
            double sy = dy >= 0 ? 1.0 : -1.0;
            return new Point(start.X + (sx * side), start.Y + (sy * side));
        }

        if (toolId is ToolIds.Line or ToolIds.Arrow)
        {
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            if (len < 1e-6)
            {
                return end;
            }

            double angle = Math.Atan2(dy, dx);
            const double step = Math.PI / 4.0;
            double snapped = Math.Round(angle / step) * step;
            return new Point(
                start.X + (len * Math.Cos(snapped)),
                start.Y + (len * Math.Sin(snapped)));
        }

        return end;
    }

    private Annotation? CreateShapeAt(Point s, Point e)
    {
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        e = ConstrainShapeEndpoint(ActiveTool, s, e, shift);
        var rect = NormalizeRect(s, e);
        return ActiveTool switch
        {
            ToolIds.Rect => new RectAnnotation
            {
                Kind = AnnotationKind.Rect,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Rect = rect,
            },
            ToolIds.Ellipse => new EllipseAnnotation
            {
                Kind = AnnotationKind.Ellipse,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Rect = rect,
            },
            ToolIds.Arrow => new ArrowAnnotation
            {
                Kind = AnnotationKind.Arrow,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Start = s,
                End = e,
            },
            ToolIds.Line => new LineAnnotation
            {
                Kind = AnnotationKind.Line,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Start = s,
                End = e,
            },
            ToolIds.Highlight => new HighlightAnnotation
            {
                Kind = AnnotationKind.Highlight,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Rect = rect,
            },
            ToolIds.Mosaic => new MosaicAnnotation
            {
                Kind = AnnotationKind.Mosaic,
                Stroke = CurrentStroke,
                StrokeWidth = CurrentStrokeWidth,
                Rect = rect,
                BlockSize = MosaicBlockSizeFromStroke(CurrentStrokeWidth),
                Effect = CurrentMosaicEffect,
            },
            _ => null,
        };
    }

    private static Rect NormalizeRect(Point a, Point b)
    {
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        var w = Math.Max(1, Math.Abs(a.X - b.X));
        var h = Math.Max(1, Math.Abs(a.Y - b.Y));
        return new Rect(x, y, w, h);
    }

    /// <summary>
    /// Show an inline TextBox at the given position for creating or editing text.
    /// </summary>
    private void BeginInlineText(Point origin, string? initialText, int existingIndex)
    {
        if (_inlineTextBox != null)
        {
            return;
        }

        // Editing existing text starts at that annotation's size (and syncs
        // the toolbar display); new text uses the current toolbar size.
        double fontSize = existingIndex >= 0 && existingIndex < Items.Count
            && Items[existingIndex] is TextAnnotation existing
            ? TextFontSizes.Clamp(existing.FontSize)
            : CurrentFontSize;
        SetCurrentFontSize(fontSize, restyleSelection: false);
        var strokeBrush = GetFrozenBrush(CurrentStroke);

        _inlineTextBox = new TextBox
        {
            Text = initialText ?? string.Empty,
            MinWidth = 60,
            MaxWidth = Math.Max(60, ActualWidth - origin.X - 8),
            FontSize = fontSize,
            Background = TextBackgroundEnabled
                ? GetFrozenBrush(Color.FromArgb(
                    (byte)Math.Round(Math.Clamp(TextBackgroundOpacity, 0, 1) * 255),
                    TextBackgroundColor.R,
                    TextBackgroundColor.G,
                    TextBackgroundColor.B))
                : Brushes.Transparent,
            BorderBrush = GetFrozenBrush(Color.FromArgb(120, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 2, 4, 2),
            Foreground = strokeBrush,
            CaretBrush = strokeBrush,

            // Multi-line editing: Shift+Enter inserts a newline (the key
            // handler below commits on plain Enter). NoWrap keeps the
            // editor's line breaks identical to the annotation's rendered
            // lines — FormattedText does not wrap, so wrapping here would
            // make the export differ from what was typed.
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FocusVisualStyle = null,
            Style = CreateInlineTextBoxStyle(),
        };
        System.Windows.Automation.AutomationProperties.SetName(
            _inlineTextBox,
            Properties.Resources.text_editor_name);

        if (initialText != null)
        {
            _inlineTextBox.SelectAll();
        }

        _inlineTextIndex = existingIndex;

        // Place the TextBox on the parent Canvas at the annotation coordinates.
        // The canvas is positioned at (Left, Top) inside the parent Canvas, so
        // that offset must be added to reach the correct screen position.
        var parent = Parent as Panel;
        if (parent == null)
        {
            _inlineTextBox = null;
            _inlineTextIndex = -1;
            return;
        }

        double parentX = Canvas.GetLeft(this);
        double parentY = Canvas.GetTop(this);
        _inlineTextBox.Tag = origin;
        parent.Children.Add(_inlineTextBox);
        Canvas.SetLeft(_inlineTextBox, origin.X + (double.IsNaN(parentX) ? 0 : parentX));
        Canvas.SetTop(_inlineTextBox, origin.Y + (double.IsNaN(parentY) ? 0 : parentY));
        Panel.SetZIndex(_inlineTextBox, 50);

        // Defer Focus() so the TextBox is attached to the visual tree first.
        Dispatcher.BeginInvoke(new Action(() => _inlineTextBox?.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        _inlineTextBox.KeyDown += OnInlineTextBoxKeyDown;
        _inlineTextBox.LostFocus += OnInlineTextBoxLostFocus;
    }

    private void OnInlineTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        // The window's tunnel handler gates these first (Enter commits,
        // Esc cancels, everything else belongs to the text box); this
        // bubble handler is the same logic for any path that reaches the
        // text box directly, plus Ctrl+= / Ctrl+- font sizing, which the
        // window gate deliberately leaves to the editor while typing.
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            CommitInlineText(restoreFocus: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelInlineText(restoreFocus: true);
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && e.Key is Key.OemPlus or Key.Add)
        {
            AdjustFontSize(1);
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && e.Key is Key.OemMinus or Key.Subtract)
        {
            AdjustFontSize(-1);
            e.Handled = true;
        }
    }

    private void OnInlineTextBoxLostFocus(object sender, RoutedEventArgs e)
    {
        CommitInlineText();
    }

    internal void CommitInlineText(bool restoreFocus = false)
    {
        if (_inlineTextBox == null)
        {
            return;
        }

        var tb = _inlineTextBox;
        _inlineTextBox = null;
        var text = (tb.Text ?? string.Empty).TrimEnd();
        var origin = (Point)(tb.Tag ?? default(Point));
        var parent = Parent as Panel;
        if (parent != null)
        {
            parent.Children.Remove(tb);
        }

        if (_inlineTextIndex >= 0 && _inlineTextIndex < Items.Count)
        {
            // Editing existing text (undoable remove/modify, incl. recolor).
            int editIndex = _inlineTextIndex;
            _inlineTextIndex = -1;
            if (string.IsNullOrWhiteSpace(text))
            {
                RemoveAt(editIndex);
            }
            else if (Items[editIndex] is TextAnnotation existing)
            {
                ModifyAt(editIndex, existing with
                {
                    Text = text,
                    FontSize = TextFontSizes.Clamp(tb.FontSize),
                    Stroke = CurrentStroke,
                    BackgroundColor = TextBackgroundEnabled ? TextBackgroundColor : null,
                    BackgroundOpacity = TextBackgroundOpacity,
                });
            }

            InvalidateVisual();
            RestoreCanvasFocus(restoreFocus);
            return;
        }

        // Creating new text
        if (!string.IsNullOrWhiteSpace(text))
        {
            Add(new TextAnnotation
            {
                Kind = AnnotationKind.Text,
                Stroke = CurrentStroke,
                StrokeWidth = 0,
                Text = text,
                Origin = origin,
                FontSize = tb.FontSize,
                BackgroundColor = TextBackgroundEnabled ? TextBackgroundColor : null,
                BackgroundOpacity = TextBackgroundOpacity,
            });
        }

        RestoreCanvasFocus(restoreFocus);
    }

    internal void CancelInlineText(bool restoreFocus = false)
    {
        if (_inlineTextBox == null)
        {
            return;
        }

        var tb = _inlineTextBox;
        _inlineTextBox = null;
        _inlineTextIndex = -1;
        var parent = Parent as Panel;
        if (parent != null)
        {
            parent.Children.Remove(tb);
        }

        InvalidateVisual();
        RestoreCanvasFocus(restoreFocus);
    }

    private void RestoreCanvasFocus(bool restoreFocus)
    {
        // Keyboard commit/cancel removes the focused text box; put focus
        // back on the canvas so Tab order and arrow nudging continue from
        // the editor surface instead of nowhere.
        if (restoreFocus)
        {
            Focus();
        }
    }

    /// <summary>
    /// Builds a thread-local <see cref="Style"/> for the inline <see cref="TextBox"/>
    /// so it never resolves PowerToys Run's implicit <c>Application.Current</c>
    /// Fluent theme style across dispatchers on the dedicated snip STA thread.
    /// </summary>
    private static Style CreateInlineTextBoxStyle()
    {
        const string xaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TextBox'>"
            + "<Border Background='{TemplateBinding Background}' "
            + "BorderBrush='{TemplateBinding BorderBrush}' "
            + "BorderThickness='{TemplateBinding BorderThickness}' "
            + "Padding='{TemplateBinding Padding}' SnapsToDevicePixels='True'>"
            + "<Border x:Name='PART_ContentHost' Background='Transparent' SnapsToDevicePixels='True'/>"
            + "</Border>"
            + "</ControlTemplate>";

        var style = new Style(typeof(TextBox));
        style.Setters.Add(new Setter(FrameworkElement.OverridesDefaultStyleProperty, true));
        style.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml)));
        return style;
    }
}
