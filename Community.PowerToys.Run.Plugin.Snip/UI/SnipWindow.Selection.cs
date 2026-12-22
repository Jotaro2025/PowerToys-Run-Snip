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

        var p = e.GetPosition(_root);

        // Inside an existing selection: AnnotationCanvas (above) or a resize
        // handle on the adorner (above) owns the event — do nothing here.
        if (_hasSelection && _selection.Contains(p))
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
        _selection = NormalizeRect(_dragStartPoint, p);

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

            _selection = default;
            _hasSelection = false;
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
            _dragMovingHandle = true;
            _dragStartPoint = e.Position;
            _dragStartSelection = _selection;
        }
        else if (e.State == SelectionAdorner.HandleDragState.Move)
        {
            var p = e.Position;
            double dx = p.X - _dragStartPoint.X;
            double dy = p.Y - _dragStartPoint.Y;
            _selection = ApplyHandle(_dragStartSelection, e.Kind, dx, dy);
            UpdateSelectionVisuals();
            UpdateMagnifierAt(p);
        }
        else
        {
            _dragMovingHandle = false;
            _magnifier.Hide();
            if (_selection.Width < 5 || _selection.Height < 5)
            {
                _hasSelection = false;
                _selection = default;
                _toolbar.Visibility = Visibility.Collapsed;
                UpdateSelectionVisuals();
            }
        }
    }

    private static Rect ApplyHandle(Rect start, SelectionAdorner.HandleKind k, double dx, double dy)
    {
        double l = start.X, t = start.Y, r = start.Right, b = start.Bottom;
        switch (k)
        {
            case SelectionAdorner.HandleKind.TopLeft: l += dx; t += dy; break;
            case SelectionAdorner.HandleKind.Top: t += dy; break;
            case SelectionAdorner.HandleKind.TopRight: r += dx; t += dy; break;
            case SelectionAdorner.HandleKind.Left: l += dx; break;
            case SelectionAdorner.HandleKind.Right: r += dx; break;
            case SelectionAdorner.HandleKind.BottomLeft: l += dx; b += dy; break;
            case SelectionAdorner.HandleKind.Bottom: b += dy; break;
            case SelectionAdorner.HandleKind.BottomRight: r += dx; b += dy; break;
        }

        double x = Math.Min(l, r), y = Math.Min(t, b);
        double w = Math.Max(1, Math.Abs(r - l));
        double h = Math.Max(1, Math.Abs(b - t));
        return new Rect(x, y, w, h);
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
            _annoCanvas.SourceOffset = new Point(0, 0);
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
    }

    private void PositionToolbar()
    {
        _toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var sz = _toolbar.DesiredSize;
        var pos = ToolbarPlacement.Compute(_selection, sz, MonitorAreaFor(_selection));
        Canvas.SetLeft(_toolbar, pos.X);
        Canvas.SetTop(_toolbar, pos.Y);
    }

    // -----------------------------------------------------------------------------------
    //  Keyboard
    // -----------------------------------------------------------------------------------
    private void OnToolbarToolChanged(object? sender, string id)
    {
        _annoCanvas.ActiveTool = id;
        _annoCanvas.ClearSelection();
        Cursor = id == ToolIds.Select
            ? Cursors.Arrow
            : Cursors.Cross;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _gifSession != null)
        {
            SafeFireAndForget.Run(
                () => StopAndSaveGifAsync(),
                "SnipWindow.StopAndSaveGifAsync",
                typeof(SnipWindow));
            e.Handled = true;
            return;
        }

        if (_scrollController is { IsActive: true } or { HasTiles: true })
        {
            if (e.Key == Key.Enter)
            {
                SafeFireAndForget.Run(
                    () => FinishScrollCaptureAndConfirmAsync(),
                    "SnipWindow.FinishScrollCaptureAndConfirmAsync",
                    typeof(SnipWindow));
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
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

        if (e.Key == Key.Escape)
        {
            Cancel();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            SafeFireAndForget.Run(
                () => DoConfirmAsync(),
                "SnipWindow.DoConfirmAsync",
                typeof(SnipWindow));
            return;
        }

        if (e.Key == Key.Delete)
        {
            _annoCanvas.DeleteSelected();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            && Keyboard.FocusedElement is not System.Windows.Controls.TextBox
            && _magnifier.HasSampledPixel)
        {
            bool copyRgb = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            CopySampledColorToClipboard(copyRgb);
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.Z)
            {
                _annoCanvas.Undo();
                e.Handled = true;
            }
            else if (e.Key == Key.Y)
            {
                _annoCanvas.Redo();
                e.Handled = true;
            }
            else if (e.Key == Key.C)
            {
                SafeFireAndForget.Run(
                    () => DoCopyAsync(),
                    "SnipWindow.DoCopyAsync",
                    typeof(SnipWindow));
                e.Handled = true;
            }
            else if (e.Key == Key.S)
            {
                SafeFireAndForget.Run(
                    () => DoSaveAsync(),
                    "SnipWindow.DoSaveAsync",
                    typeof(SnipWindow));
                e.Handled = true;
            }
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

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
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

        _hoveredSnapDipRect = targetScreenRect.HasValue
            ? WindowSnapService.ScreenRectToOverlayDip(targetScreenRect.Value, _physicalBounds, _logicalSize)
            : null;
        UpdateSelectionVisuals();
    }
}
