// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class SnipWindow
{
    // -----------------------------------------------------------------------------------
    //  Selection drag (creating a new region)
    // -----------------------------------------------------------------------------------
    private void OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // The aspect chip's right-click opens the custom-ratio prompt.
        // This tunnel handler runs before the chip's own handler, so
        // without the exemption right-clicking the chip cancelled the
        // whole session and the prompt could never open.
        if (_toolbar.IsAspectChipSource(e.OriginalSource))
        {
            _annoCanvas.CommitInlineText();
            if (IsShortcutHelpOpen)
            {
                HideShortcutHelp();
            }

            return;
        }

        // Right-click mirrors Esc: while inline text editing (or the help
        // panel) is open it dismisses that first, not the whole session.
        if (_annoCanvas.IsInlineTextEditing)
        {
            _annoCanvas.CancelInlineText(restoreFocus: true);
            e.Handled = true;
            return;
        }

        if (IsShortcutHelpOpen)
        {
            HideShortcutHelp();
            e.Handled = true;
            return;
        }

        // Same as Esc / Cancel. After scroll stop, discard frames only.
        if (_scrollController is { HasTiles: true, IsActive: false })
        {
            SafeFireAndForget.Run(
                () => DiscardScrollTilesAsync(),
                "SnipWindow.DiscardScrollTilesAsync",
                typeof(SnipWindow));
        }
        else if (_scrollController is { IsActive: true })
        {
            SafeFireAndForget.Run(
                () => StopScrollCaptureAsync(),
                "SnipWindow.StopScrollCaptureAsync",
                typeof(SnipWindow));
        }
        else
        {
            Cancel();
        }

        e.Handled = true;
    }

    private void OnRootPointerPressed(object sender, MouseButtonEventArgs e)
    {
        // Selection drag is left-button only (handler is MouseLeftButtonDown).
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (_dragMovingHandle)
        {
            return;
        }

        // Starting a new selection drag commits any inline text first
        // (clicks inside the selection commit via the canvas); leaving
        // the editor open over a discarded selection let Enter commit
        // text into a selection it was never part of.
        _annoCanvas.CommitInlineText();

        var p = e.GetPosition(_root);

        // Inside an existing selection: AnnotationCanvas (above) or a resize
        // handle on the adorner (above) owns the event — do nothing here.
        if (_hasSelection && _selection.Contains(p))
        {
            return;
        }

        // Editing an existing image: clicks in the dimmed area around the image
        // must not discard the selection (there is nothing to select out there).
        if (!_imageRect.IsEmpty && !_imageRect.Contains(p))
        {
            return;
        }

        _dragCreating = true;
        _dragStartPoint = p;
        _dragStartSelection = default;
        _hasSelection = false;
        _selection = new Rect(p.X, p.Y, 0, 0);
        _toolbar.Visibility = Visibility.Collapsed;
        _inputCatcher.CaptureMouse();
        e.Handled = true;
    }

    private void OnRootPointerMoved(object sender, MouseEventArgs e)
    {
        // Handler is registered on both _inputCatcher and _root; the event bubbles
        // from the catcher through the root, so skip the second hop of the same move.
        if (ReferenceEquals(e, _lastHandledMouseMove))
        {
            return;
        }

        _lastHandledMouseMove = e;
        var p = e.GetPosition(_root);
        if (!_dragCreating)
        {
            UpdateMagnifierAt(p);
            _lastHoverDipPoint = p;
            if (!_hasSelection)
            {
                UpdateHoverWindowSnap(p);
            }

            return;
        }

        _lastHoverDipPoint = p;
        _hoveredSnapDipRect = null;
        var mode = EffectiveAspectRatio;
        _selection = SelectionGeometry.ConstrainDrag(_dragStartPoint, p, EffectiveAspectRatioValue, SelectionBounds);
        if (!_imageRect.IsEmpty && mode == AspectRatioMode.Free)
        {
            // A crop of an existing image can never extend past the image.
            // (Locked modes are already bounded by the image rect, and
            // clamping here would break the ratio.)
            var clamped = ImageEditLayout.ClampToBounds(_selection, _imageRect);
            _selection = clamped.IsEmpty ? new Rect(p.X, p.Y, 0, 0) : clamped;
        }

        // After the selection update so the HUD shows the current selection size.
        UpdateMagnifierAt(p);
        UpdateSelectionVisuals();
        e.Handled = true;
    }

    private void OnRootPointerReleased(object sender, MouseButtonEventArgs e)
    {
        if (!_dragCreating)
        {
            return;
        }

        _dragCreating = false;
        _inputCatcher.ReleaseMouseCapture();
        if (_selection.Width < 5 || _selection.Height < 5)
        {
            if (_hoveredSnapDipRect is { Width: >= 5, Height: >= 5 } snapRect)
            {
                _selection = snapRect;
                _hoveredSnapDipRect = null;
                _hasSelection = true;
                UpdateSelectionVisuals();
                _annoCanvas.Focus();
                e.Handled = true;
                return;
            }

            if (!_imageRect.IsEmpty)
            {
                // A click (not a drag) inside the image restores the full-image
                // selection instead of leaving the editor with no selection.
                _selection = _imageRect;
                _hasSelection = true;
            }
            else
            {
                _selection = default;
                _hasSelection = false;
            }

            UpdateSelectionVisuals();
            return;
        }

        _hasSelection = true;
        UpdateSelectionVisuals();
        _annoCanvas.Focus();
        e.Handled = true;
    }

    // -----------------------------------------------------------------------------------
    //  Resize handles
    // -----------------------------------------------------------------------------------
    private void OnHandleDrag(object? sender, SelectionAdorner.HandleDragEventArgs e)
    {
        if (e.State == SelectionAdorner.HandleDragState.Start)
        {
            _annoCanvas.CommitInlineText();
            _dragMovingHandle = true;
            _dragStartPoint = e.Position;
            _dragStartSelection = _selection;
        }
        else if (e.State == SelectionAdorner.HandleDragState.Move)
        {
            _lastHandleKind = e.Kind;
            _lastHandlePosition = e.Position;
            RefreshHandleSelection();
            UpdateSelectionVisuals();
            UpdateMagnifierAt(e.Position);
        }
        else
        {
            _dragMovingHandle = false;
            _magnifier.Hide();
            if (_selection.Width < 5 || _selection.Height < 5)
            {
                if (!_imageRect.IsEmpty)
                {
                    _selection = _imageRect;
                    _hasSelection = true;
                }
                else
                {
                    _hasSelection = false;
                    _selection = default;
                    _toolbar.Visibility = Visibility.Collapsed;
                }

                UpdateSelectionVisuals();
            }
        }
    }

    private SelectionAdorner.HandleKind _lastHandleKind;

    private Point _lastHandlePosition;

    /// <summary>Recomputes the selection for the in-flight handle drag (also on Shift toggle).</summary>
    private void RefreshHandleSelection()
    {
        double dx = _lastHandlePosition.X - _dragStartPoint.X;
        double dy = _lastHandlePosition.Y - _dragStartPoint.Y;
        var mode = EffectiveAspectRatio;
        var handle = _lastHandleKind switch
        {
            SelectionAdorner.HandleKind.TopLeft => SelectionResizeHandle.TopLeft,
            SelectionAdorner.HandleKind.Top => SelectionResizeHandle.Top,
            SelectionAdorner.HandleKind.TopRight => SelectionResizeHandle.TopRight,
            SelectionAdorner.HandleKind.Left => SelectionResizeHandle.Left,
            SelectionAdorner.HandleKind.Right => SelectionResizeHandle.Right,
            SelectionAdorner.HandleKind.BottomLeft => SelectionResizeHandle.BottomLeft,
            SelectionAdorner.HandleKind.Bottom => SelectionResizeHandle.Bottom,
            _ => SelectionResizeHandle.BottomRight,
        };
        _selection = SelectionGeometry.Resize(
            _dragStartSelection,
            handle,
            dx,
            dy,
            EffectiveAspectRatioValue,
            SelectionBounds);
        if (!_imageRect.IsEmpty && mode == AspectRatioMode.Free)
        {
            var clamped = ImageEditLayout.ClampToBounds(_selection, _imageRect);
            if (!clamped.IsEmpty)
            {
                _selection = clamped;
            }
        }
    }

    /// <summary>Recomputes an in-flight drag after Shift (temporary 1:1) toggles.</summary>
    private void RefreshDragSelection()
    {
        if (_dragCreating)
        {
            var mode = EffectiveAspectRatio;
            _selection = SelectionGeometry.ConstrainDrag(
                _dragStartPoint,
                _lastHoverDipPoint,
                EffectiveAspectRatioValue,
                SelectionBounds);
            if (!_imageRect.IsEmpty && mode == AspectRatioMode.Free)
            {
                var clamped = ImageEditLayout.ClampToBounds(_selection, _imageRect);
                _selection = clamped.IsEmpty
                    ? new Rect(_lastHoverDipPoint.X, _lastHoverDipPoint.Y, 0, 0)
                    : clamped;
            }

            UpdateSelectionVisuals();
        }
        else if (_dragMovingHandle)
        {
            RefreshHandleSelection();
            UpdateSelectionVisuals();
        }
    }

    // -----------------------------------------------------------------------------------
    //  Visual update
    // -----------------------------------------------------------------------------------
    private void UpdateSelectionVisuals()
    {
        if (ShouldShowSelectionVignette())
        {
            _dimPath.Fill = _selectionDimBrush;

            // Reuse mutable geometries: allocating a full-screen RectangleGeometry +
            // CombinedGeometry(Xor) per mouse move forces a re-tessellation each drag.
            if (_dimOuterGeometry == null)
            {
                _dimOuterGeometry = new RectangleGeometry(new Rect(0, 0, _logicalSize.Width, _logicalSize.Height));
            }
            else
            {
                _dimOuterGeometry.Rect = new Rect(0, 0, _logicalSize.Width, _logicalSize.Height);
            }

            _dimInnerGeometry.Rect = _selection;
            if (_dimCombinedGeometry == null)
            {
                _dimCombinedGeometry = new CombinedGeometry(
                    GeometryCombineMode.Xor,
                    _dimOuterGeometry,
                    _dimInnerGeometry);
            }

            // The idle / snap-preview branches may have pointed Data at the
            // hole-less outer geometry; always re-bind to the holed combined
            // geometry here, or the mask stays uniform-fullscreen and the
            // selection interior renders identical to the dimmed outside.
            if (!ReferenceEquals(_dimPath.Data, _dimCombinedGeometry))
            {
                _dimPath.Data = _dimCombinedGeometry;
            }

            _dimPath.Visibility = Visibility.Visible;

            // Annotations live in capture/screen coordinates; clip to the selection for display.
            _annoCanvas.Width = _logicalSize.Width;
            _annoCanvas.Height = _logicalSize.Height;
            Canvas.SetLeft(_annoCanvas, 0);
            Canvas.SetTop(_annoCanvas, 0);
            _annoCanvas.SourceOffset = _imageRect.IsEmpty
                ? new Point(0, 0)
                : new Point(-_imageRect.X, -_imageRect.Y);
            if (_annoCanvasClipGeometry == null)
            {
                _annoCanvasClipGeometry = new RectangleGeometry(_selection);
                _annoCanvas.Clip = _annoCanvasClipGeometry;
            }
            else
            {
                _annoCanvasClipGeometry.Rect = _selection;
            }

            _annoCanvas.Visibility = Visibility.Visible;

            _toolbar.Visibility = _hasSelection ? Visibility.Visible : Visibility.Collapsed;
            if (_hasSelection)
            {
                PositionToolbar();
            }
        }
        else
        {
            if (_dimOuterGeometry == null)
            {
                _dimOuterGeometry = new RectangleGeometry(new Rect(0, 0, _logicalSize.Width, _logicalSize.Height));
            }
            else
            {
                _dimOuterGeometry.Rect = new Rect(0, 0, _logicalSize.Width, _logicalSize.Height);
            }

            if (_hoveredSnapDipRect is { Width: >= 5, Height: >= 5 } snap)
            {
                _dimPath.Fill = _selectionDimBrush;
                _dimInnerGeometry.Rect = snap;
                if (_dimCombinedGeometry == null)
                {
                    _dimCombinedGeometry = new CombinedGeometry(
                        GeometryCombineMode.Xor,
                        _dimOuterGeometry,
                        _dimInnerGeometry);
                    _dimPath.Data = _dimCombinedGeometry;
                }

                Canvas.SetLeft(_snapPreviewRect, snap.X);
                Canvas.SetTop(_snapPreviewRect, snap.Y);
                _snapPreviewRect.Width = snap.Width;
                _snapPreviewRect.Height = snap.Height;
                _snapPreviewRect.Visibility = Visibility.Visible;
            }
            else
            {
                _dimPath.Fill = _idleDimBrush;
                _dimPath.Data = _dimOuterGeometry;
                _snapPreviewRect.Visibility = Visibility.Collapsed;
            }

            _dimPath.Visibility = Visibility.Visible;
            _annoCanvas.Visibility = Visibility.Collapsed;
            _toolbar.Visibility = Visibility.Collapsed;
        }

        if (_hasSelection && !_dragCreating && !_dragMovingHandle)
        {
            _magnifier.Hide();
        }

        if (ShouldShowSelectionVignette())
        {
            _snapPreviewRect.Visibility = Visibility.Collapsed;
        }

        _adorner.Selection = _selection;
        _adorner.IsVisible = _hasSelection || _dragCreating;
        _adorner.UpdateLayout();
        UpdateSelectionSizeLabel();
    }

    private void PositionToolbar()
    {
        // Fit first (wrap groups / scale down on small or high-DPI
        // monitors), then place the measured size inside the monitor
        // holding the selection.
        var area = MonitorAreaFor(_selection);
        _toolbar.ConstrainToViewport(area.Size);
        var sz = _toolbar.DesiredSize;
        var pos = ToolbarPlacement.Compute(_selection, sz, area);
        Canvas.SetLeft(_toolbar, pos.X);
        Canvas.SetTop(_toolbar, pos.Y);
    }

    // -----------------------------------------------------------------------------------
    //  Keyboard
    // -----------------------------------------------------------------------------------
    private void OnToolbarToolChanged(object? sender, string id)
    {
        // Switching tools ends the inline edit (keyboard tool digits
        // are gated while typing; this covers mouse tool clicks, which
        // preserve focus and would otherwise leave the editor open
        // under the new tool).
        _annoCanvas.CommitInlineText();
        _annoCanvas.ActiveTool = id;
        _annoCanvas.ClearSelection();
        Cursor = id == ToolIds.Select
            ? Cursors.Arrow
            : Cursors.Cross;
        if (_toolbar.Visibility == Visibility.Visible)
        {
            PositionToolbar();
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // IME composition keys belong to the text box/IME: Enter that
        // confirms a candidate and Esc that cancels composition must
        // not commit/cancel the whole inline edit.
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return;
        }

        // Held Enter/Esc must act once, not cascade through the layers
        // they dismiss: Enter held to commit inline text (or close
        // help, or activate a toolbar button) repeated into confirming
        // the whole image, and Esc held to cancel the edit/help
        // repeated into cancelling the session. Shift+Enter repeats
        // still reach the text box as newlines.
        if (e.IsRepeat
            && (e.Key == Key.Escape
                || (e.Key == Key.Enter
                    && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)))
        {
            e.Handled = true;
            return;
        }

        // P0 gate: this tunnel handler runs before the inline text box, so
        // without this check Enter confirmed the whole image, Esc cancelled
        // the session, Delete deleted the selected annotation and
        // Ctrl+C/Z/Y/S copied/undid/redid/saved the image while the user
        // was typing. While editing, Enter commits the text, Esc cancels
        // the edit, and every other key belongs to the text box (returning
        // unhandled lets it receive caret/copy/undo keystrokes).
        var gate = EditorShortcuts.GateFor(
            e.Key,
            Keyboard.Modifiers,
            _annoCanvas.IsInlineTextEditing,
            Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase);
        if (gate == EditorKeyGate.CommitInlineText)
        {
            _annoCanvas.CommitInlineText(restoreFocus: true);
            e.Handled = true;
            return;
        }

        if (gate == EditorKeyGate.CancelInlineText)
        {
            _annoCanvas.CancelInlineText(restoreFocus: true);
            e.Handled = true;
            return;
        }

        if (gate == EditorKeyGate.SuppressWindowShortcuts)
        {
            return;
        }

        // Help panel is modal to the keyboard: close keys dismiss it,
        // everything else is swallowed so Enter cannot confirm underneath.
        if (IsShortcutHelpOpen)
        {
            // Plain close keys only: Ctrl+Enter / Ctrl+Space / Shift+Esc
            // are not "close help" chords and stay swallowed.
            if ((Keyboard.Modifiers == ModifierKeys.None
                    && e.Key is Key.Escape or Key.Enter or Key.F1 or Key.Space)
                || EditorShortcuts.Resolve(e.Key, Keyboard.Modifiers).Kind == EditorShortcutKind.Help)
            {
                HideShortcutHelp();
            }

            e.Handled = true;
            return;
        }

        // Toolbar popover is the top keyboard layer: Esc closes only the
        // popover (not the whole session), and Enter/Space/Up/Down belong
        // to the focused menu item instead of confirming the image.
        if (_toolbar.HasOpenPopover)
        {
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                _toolbar.CloseOpenPopover();
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.None
                && e.Key is Key.Enter or Key.Space or Key.Up or Key.Down)
            {
                return;
            }
        }

        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && _gifSession != null)
        {
            SafeFireAndForget.Run(
                () => StopAndSaveGifAsync(),
                "SnipWindow.StopAndSaveGifAsync",
                typeof(SnipWindow));
            e.Handled = true;
            return;
        }

        // Scroll/GIF capture owns the session: its Enter/Esc meanings
        // below replace confirm/cancel, and the historical annotation
        // keys further down (Delete, arrow nudge, R, C, Ctrl+Z/Y/C/S)
        // must not mutate the selection/annotations mid-capture. Tab /
        // Space / arrows on a focused toolbar control still work —
        // those never reach the guarded branches. With tiles pending
        // (capture stopped, awaiting stitch) annotation keys work
        // again, but selection-changing keys (nudge, R) stay blocked:
        // the tiles were captured for the current selection.
        bool captureRunning = _gifSession != null
            || _scrollController is { IsActive: true };
        bool scrollTilesPending = _scrollController is { HasTiles: true, IsActive: false };

        if (_scrollController is { IsActive: true } or { HasTiles: true })
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                SafeFireAndForget.Run(
                    () => FinishScrollCaptureAndConfirmAsync(),
                    "SnipWindow.FinishScrollCaptureAndConfirmAsync",
                    typeof(SnipWindow));
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_scrollController.IsActive)
                {
                    // Stop capturing but keep tiles (toolbar Stop / Esc while rolling).
                    SafeFireAndForget.Run(
                        () => StopScrollCaptureAsync(),
                        "SnipWindow.StopScrollCaptureAsync",
                        typeof(SnipWindow));
                }
                else
                {
                    // After stop: discard scroll frames only — keep selection / snip session.
                    SafeFireAndForget.Run(
                        () => DiscardScrollTilesAsync(),
                        "SnipWindow.DiscardScrollTilesAsync",
                        typeof(SnipWindow));
                }

                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            Cancel();
            e.Handled = true;
            return;
        }

        // Plain Enter only: Shift/Ctrl+Enter are the inline editor's
        // newline/commit chords and the aspect chip's secondary
        // activation, never a whole-image confirm.
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
            && !captureRunning && !scrollTilesPending)
        {
            // A keyboard-focused toolbar button activates on Enter (its
            // own KeyDown); confirming the image here would make every
            // toolbar button unreachable by keyboard.
            if (Keyboard.FocusedElement is ToolbarControlBase)
            {
                return;
            }

            SafeFireAndForget.Run(
                () => DoConfirmAsync(),
                "SnipWindow.DoConfirmAsync",
                typeof(SnipWindow));
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete
            && Keyboard.Modifiers == ModifierKeys.None
            && !e.IsRepeat
            && !captureRunning
            && !IsInteractiveControlFocus(Keyboard.FocusedElement))
        {
            _annoCanvas.DeleteSelected();
            e.Handled = true;
            return;
        }

        // Arrow keys nudge the selection by 1 physical pixel; Ctrl moves
        // 10 px, Shift resizes instead of moving (Ctrl+Shift resizes 10 px).
        // The toolbar ratio lock is kept while resizing; Shift here means
        // resize, so the drag-time temporary 1:1 (EffectiveAspectRatio)
        // deliberately does not apply. Not while typing text, dragging, or
        // scroll-capturing (handled above).
        if (_hasSelection && !_dragCreating && !_dragMovingHandle
            && !captureRunning && !scrollTilesPending
            && e.Key is Key.Left or Key.Right or Key.Up or Key.Down
            && (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            && !IsInteractiveControlFocus(Keyboard.FocusedElement))
        {
            bool resize = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            double stepPx = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control ? 10 : 1;
            double step = stepPx / Math.Max(0.01, _dpiScale);
            double dx = e.Key switch { Key.Left => -step, Key.Right => step, _ => 0 };
            double dy = e.Key switch { Key.Up => -step, Key.Down => step, _ => 0 };
            _selection = SelectionGeometry.Nudge(
                _selection,
                dx,
                dy,
                resize,
                _toolbar.AspectRatioValue,
                SelectionBounds);
            UpdateSelectionVisuals();
            e.Handled = true;
            return;
        }

        // R cycles the aspect-ratio lock (also before a selection exists, so
        // the ratio can be chosen before dragging). Not while typing text,
        // and not on key repeat (holding R spun through the ratios).
        if (e.Key == Key.R
            && !e.IsRepeat
            && !captureRunning && !scrollTilesPending
            && Keyboard.Modifiers == ModifierKeys.None
            && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            _toolbar.SetAspectRatio(SelectionGeometry.Next(_toolbar.AspectRatio));
            e.Handled = true;
            return;
        }

        if (e.Key is Key.LeftShift or Key.RightShift)
        {
            RefreshDragSelection();
        }

        if (e.Key == Key.C
            && !e.IsRepeat
            && !captureRunning
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            && Keyboard.FocusedElement is not System.Windows.Controls.TextBox
            && _magnifier.HasSampledPixel)
        {
            bool copyRgb = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            CopySampledColorToClipboard(copyRgb);
            e.Handled = true;
            return;
        }

        if (!captureRunning
            && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            // Undo/redo repeat while held (stepping through history);
            // copy/save act once. Ctrl+Shift+C/S are not copy/save —
            // Shift only has meaning on the redo chord.
            if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                // Refused while an annotation drag is in flight (the
                // canvas enforces this too, covering the toolbar buttons).
                if (!_annoCanvas.IsDragInProgress)
                {
                    _annoCanvas.Undo();
                }

                e.Handled = true;
            }
            else if (e.Key == Key.Y
                || (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift))
            {
                if (!_annoCanvas.IsDragInProgress)
                {
                    _annoCanvas.Redo();
                }

                e.Handled = true;
            }
            else if (e.Key == Key.C
                && !e.IsRepeat
                && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                SafeFireAndForget.Run(
                    () => DoCopyAsync(),
                    "SnipWindow.DoCopyAsync",
                    typeof(SnipWindow));
                e.Handled = true;
            }
            else if (e.Key == Key.S
                && !e.IsRepeat
                && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                SafeFireAndForget.Run(
                    () => DoSaveAsync(),
                    "SnipWindow.DoSaveAsync",
                    typeof(SnipWindow));
                e.Handled = true;
            }
        }

        if (TryHandleEditorShortcut(e))
        {
            return;
        }

        if (!_hasSelection && !_dragCreating
            && (e.Key == Key.Tab || e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl))
        {
            UpdateHoverWindowSnap(_lastHoverDipPoint);
            if (e.Key == Key.Tab)
            {
                e.Handled = true;
            }
        }
    }

    /// <summary>
    /// Dispatches the editor shortcuts mapped by <see cref="EditorShortcuts"/>
    /// (tools, colors, width, font size, OCR/QR/translate/pin, scroll/GIF,
    /// help). Suppressed while a drag is in flight or scroll/GIF capture is
    /// running — the toolbar groups for those actions are hidden then, and
    /// switching tools mid-drag would corrupt the drag bookkeeping. Action
    /// shortcuts additionally need a selection, like their toolbar buttons.
    /// </summary>
    private bool TryHandleEditorShortcut(KeyEventArgs e)
    {
        var shortcut = EditorShortcuts.Resolve(e.Key, Keyboard.Modifiers);
        if (shortcut.Kind == EditorShortcutKind.None
            || _dragCreating
            || _dragMovingHandle
            || _annoCanvas.IsDragInProgress
            || _scrollController is { IsActive: true } or { HasTiles: true }
            || _gifSession != null)
        {
            return false;
        }

        // Only stepping shortcuts repeat while held. Everything else
        // acts once per press: holding O/Q/T/P relaunched OCR/QR/
        // translate/pin, holding G/Shift+R toggled scroll/GIF capture,
        // holding ?/F1 flickered help, holding 0 cycled the mosaic
        // effect, and holding Shift+T flipped the text background at
        // key-repeat rate.
        if (e.IsRepeat
            && shortcut.Kind is not (EditorShortcutKind.FontSizeSmaller
                or EditorShortcutKind.FontSizeLarger
                or EditorShortcutKind.StrokeWidthPrevious
                or EditorShortcutKind.StrokeWidthNext))
        {
            e.Handled = true;
            return true;
        }

        switch (shortcut.Kind)
        {
            case EditorShortcutKind.Help:
                ToggleShortcutHelp();
                break;
            case EditorShortcutKind.Tool when shortcut.ToolId != null:
                _toolbar.SetActiveTool(shortcut.ToolId);
                break;
            case EditorShortcutKind.Color:
                _toolbar.SelectColorByIndex(shortcut.ColorIndex);
                break;
            case EditorShortcutKind.CustomColor:
                _toolbar.OpenCustomColorPicker();
                break;
            case EditorShortcutKind.StrokeWidthPrevious:
                _toolbar.CycleStrokeWidth(-1);
                break;
            case EditorShortcutKind.StrokeWidthNext:
                _toolbar.CycleStrokeWidth(1);
                break;
            case EditorShortcutKind.FontSizeSmaller:
                _annoCanvas.AdjustFontSize(-1);
                break;
            case EditorShortcutKind.FontSizeLarger:
                _annoCanvas.AdjustFontSize(1);
                break;
            case EditorShortcutKind.ToggleTextBackground:
                _toolbar.ToggleTextBackground();
                break;
            case EditorShortcutKind.ExtractText when _hasSelection:
                SafeFireAndForget.Run(
                    () => DoExtractTextAsync(),
                    "SnipWindow.DoExtractTextAsync",
                    typeof(SnipWindow));
                break;
            case EditorShortcutKind.ScanQr when _hasSelection:
                SafeFireAndForget.Run(
                    () => DoExtractTextAsync(),
                    "SnipWindow.DoExtractTextAsync (scan QR)",
                    typeof(SnipWindow));
                break;
            case EditorShortcutKind.TranslateImage when _hasSelection:
                SafeFireAndForget.Run(
                    () => DoTranslateImageAsync(),
                    "SnipWindow.DoTranslateImageAsync",
                    typeof(SnipWindow));
                break;
            case EditorShortcutKind.Pin when _hasSelection:
                SafeFireAndForget.Run(
                    () => DoPinAsync(),
                    "SnipWindow.DoPinAsync",
                    typeof(SnipWindow));
                break;
            case EditorShortcutKind.ScrollCapture when _hasSelection && _toolbar.EnableScrollCapture:
                OnScrollCaptureToggled(this, EventArgs.Empty);
                break;
            case EditorShortcutKind.ScrollUpCapture when _hasSelection && _toolbar.EnableScrollCapture:
                OnScrollUpCaptureToggled(this, EventArgs.Empty);
                break;
            case EditorShortcutKind.RecordGif when _hasSelection && _toolbar.EnableGifRecording:
                OnRecordGifToggled(this, EventArgs.Empty);
                break;
            case EditorShortcutKind.RotateClockwise when _hasSelection:
                ApplyImageTransform(ImageTransformKind.RotateClockwise);
                break;
            case EditorShortcutKind.RotateCounterClockwise when _hasSelection:
                ApplyImageTransform(ImageTransformKind.RotateCounterClockwise);
                break;
            case EditorShortcutKind.FlipHorizontal when _hasSelection:
                ApplyImageTransform(ImageTransformKind.FlipHorizontal);
                break;
            case EditorShortcutKind.FlipVertical when _hasSelection:
                ApplyImageTransform(ImageTransformKind.FlipVertical);
                break;
            default:
                return false;
        }

        e.Handled = true;
        return true;
    }

    /// <summary>
    /// True when keyboard focus sits on a control that consumes arrow
    /// keys itself — a toolbar button (focus navigation / activation),
    /// slider or scrollbar (value change), combo/list/tab selector
    /// (selection change), or a text editor (caret move). Arrow-key
    /// selection nudging must not steal those keystrokes; it only
    /// applies when focus is on the canvas / overlay surface.
    /// </summary>
    internal static bool IsInteractiveControlFocus(object? focused)
        => focused is ToolbarControlBase
            or System.Windows.Controls.Primitives.ButtonBase
            or System.Windows.Controls.Primitives.RangeBase
            or System.Windows.Controls.Primitives.Selector
            or System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.DatePicker
            or System.Windows.Controls.TreeView
            or System.Windows.Controls.DataGrid;

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift)
        {
            RefreshDragSelection();
        }

        if (!_hasSelection && !_dragCreating
            && (e.Key == Key.Tab || e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl))
        {
            UpdateHoverWindowSnap(_lastHoverDipPoint);
        }
    }

    /// <summary>Min interval between UIA sub-element hit queries (cross-process COM round-trip).</summary>
    private static readonly TimeSpan UiaSnapThrottle = TimeSpan.FromMilliseconds(50);

    private DateTime _lastUiaSnapUtc = DateTime.MinValue;

    private Int32Rect? _lastUiaTargetScreenRect;

    private void UpdateHoverWindowSnap(Point dipPoint)
    {
        if (!_imageRect.IsEmpty)
        {
            // Editing an existing image: never snap to desktop windows.
            _hoveredSnapDipRect = null;
            return;
        }

        int screenX = _physicalBounds.X + (int)Math.Round(dipPoint.X * _dpiScale);
        int screenY = _physicalBounds.Y + (int)Math.Round(dipPoint.Y * _dpiScale);

        bool uiaSubElementMode = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            || Keyboard.IsKeyDown(Key.Tab);

        Int32Rect? targetScreenRect = null;
        if (uiaSubElementMode)
        {
            // UIA FromPoint is a 10-100ms cross-proc COM call; throttle per-move repeats.
            var now = DateTime.UtcNow;
            if ((now - _lastUiaSnapUtc) >= UiaSnapThrottle)
            {
                _lastUiaSnapUtc = now;
                if (WindowSnapService.TryFindSubElementBounds(
                        _windowCandidates,
                        TryGetHwnd(),
                        screenX,
                        screenY,
                        out Int32Rect subBounds))
                {
                    targetScreenRect = subBounds;
                    _snapPreviewRect.Stroke = SnapHoverStroke;
                }
            }
            else
            {
                targetScreenRect = _lastUiaTargetScreenRect;
            }
        }
        else if (WindowSnapService.FindHoveredWindow(_windowCandidates, screenX, screenY) is { } win)
        {
            targetScreenRect = win.ScreenBounds;
            _snapPreviewRect.Stroke = SnapWindowStroke;
        }

        if (uiaSubElementMode)
        {
            _lastUiaTargetScreenRect = targetScreenRect;
        }

        var newSnapDipRect = targetScreenRect.HasValue
            ? WindowSnapService.ScreenRectToOverlayDip(targetScreenRect.Value, _physicalBounds, _logicalSize)
            : null;

        // Hovering inside the same window fires this per mouse move; when
        // the snap target (and its stroke) is unchanged the visuals are
        // already correct, so skip the full refresh.
        bool unchanged = Nullable.Equals(newSnapDipRect, _hoveredSnapDipRect)
            && ReferenceEquals(_snapPreviewRect.Stroke, _lastSnapStroke);
        _hoveredSnapDipRect = newSnapDipRect;
        _lastSnapStroke = _snapPreviewRect.Stroke;
        if (!unchanged)
        {
            UpdateSelectionVisuals();
        }
    }
}
