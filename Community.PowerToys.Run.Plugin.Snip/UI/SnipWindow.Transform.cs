// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class SnipWindow
{
    /// <summary>
    /// Rotates (90° CW/CCW) or flips (horizontal/vertical) the active image
    /// and remaps all annotations into the new orientation. When invoked
    /// during a live desktop capture, the current selection is cropped and
    /// promoted into centered image-edit mode first.
    /// </summary>
    internal void ApplyImageTransform(ImageTransformKind kind)
    {
        if (!_hasSelection
            || _source == null
            || _disposed
            || ExportBusy
            || _dragCreating
            || _dragMovingHandle
            || _annoCanvas.IsDragInProgress
            || _scrollController is { IsActive: true } or { HasTiles: true }
            || _gifSession != null)
        {
            return;
        }

        _annoCanvas.CommitInlineText();

        try
        {
            var area = MonitorAreaFor(_selection);
            WriteableBitmap baseBitmap = _source;
            Rect oldBounds = _imageRect;
            var currentItems = _annoCanvas.Items.ToList();

            if (_imageRect.IsEmpty)
            {
                // Live capture: crop the selected physical rect and promote into centered image-edit mode.
                int x = Math.Clamp((int)Math.Round(_selection.X * _dpiScale), 0, Math.Max(0, _source.PixelWidth - 1));
                int y = Math.Clamp((int)Math.Round(_selection.Y * _dpiScale), 0, Math.Max(0, _source.PixelHeight - 1));
                int w = Math.Max(1, Math.Min((int)Math.Round(_selection.Width * _dpiScale), _source.PixelWidth - x));
                int h = Math.Max(1, Math.Min((int)Math.Round(_selection.Height * _dpiScale), _source.PixelHeight - y));

                var cropped = new CroppedBitmap(_source, new Int32Rect(x, y, w, h));
                baseBitmap = new WriteableBitmap(cropped);
                var (promotedRectLocal, promotedDpi) = ImageEditLayout.Compute(
                    baseBitmap.PixelWidth,
                    baseBitmap.PixelHeight,
                    area.Width,
                    area.Height,
                    _windowDpiScale);
                var promotedRect = new Rect(
                    area.X + promotedRectLocal.X,
                    area.Y + promotedRectLocal.Y,
                    promotedRectLocal.Width,
                    promotedRectLocal.Height);

                currentItems = currentItems
                    .Select(a => BitmapTransformHelper.RemapAnnotation(a, _selection, promotedRect))
                    .ToList();
                oldBounds = promotedRect;
                _dpiScale = promotedDpi;
                _toolbar.DisableLiveDesktopCaptureTools();
            }

            WriteableBitmap transformed = BitmapTransformHelper.TransformBitmap(baseBitmap, kind);
            var (newRectLocal, newPixelsPerDip) = ImageEditLayout.Compute(
                transformed.PixelWidth,
                transformed.PixelHeight,
                area.Width,
                area.Height,
                _windowDpiScale);
            var newBounds = new Rect(
                area.X + newRectLocal.X,
                area.Y + newRectLocal.Y,
                newRectLocal.Width,
                newRectLocal.Height);

            double scaleRatio = _dpiScale > 0 && newPixelsPerDip > 0
                ? _dpiScale / newPixelsPerDip
                : 1.0;
            var transformedAnnotations = currentItems
                .Select(a => BitmapTransformHelper.TransformAnnotation(a, oldBounds, newBounds, scaleRatio, kind))
                .ToList();

            _source = transformed;
            _imageRect = newBounds;
            _dpiScale = newPixelsPerDip;
            _selection = newBounds;
            _hasSelection = true;

            _screenshotImage.Source = BitmapPreview.ForOverlay(transformed);
            _screenshotImage.Width = newBounds.Width;
            _screenshotImage.Height = newBounds.Height;
            Canvas.SetLeft(_screenshotImage, newBounds.X);
            Canvas.SetTop(_screenshotImage, newBounds.Y);

            _annoCanvas.SourceBitmap = transformed;
            _annoCanvas.SourceOffset = new Point(-newBounds.X, -newBounds.Y);
            _annoCanvas.SourceDpiScale = _dpiScale;
            _annoCanvas.ReplaceAllTransformed(transformedAnnotations);

            UpdateSelectionVisuals();
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow ApplyImageTransform failed: {ex.Message}", ex, GetType());
        }
    }
}
