// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class SnipWindow
{
    private async Task DoSaveAsync()
    {
        if (_disposed || !_hasSelection || _exportBusy)
        {
            return;
        }

        try
        {
            DismissSessionChild(restoreOverlay: false);
            var built = await BuildAndEncodeAsync(beautify: true).ConfigureAwait(true);
            if (built == null)
            {
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Properties.Resources.save_dialog_title,
                DefaultExt = ".png",
                FileName = ScreenshotFileSaver.BuildFileName(
                    _settings.FileNameTemplate,
                    built.Value.Bitmap.PixelWidth,
                    built.Value.Bitmap.PixelHeight),
                Filter = Properties.Resources.save_dialog_filter,
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            var path = dialog.FileName;
            var format = PngEncoder.FormatFromPath(path);
            try
            {
                if (format == ImageFileFormat.Png && built.Value.Png != null)
                {
                    await File.WriteAllBytesAsync(path, built.Value.Png).ConfigureAwait(true);
                }
                else
                {
                    await PngEncoder.EncodeToFileAsync(built.Value.Bitmap, path, format, _settings.JpegQuality).ConfigureAwait(true);
                }
            }
            catch (WebPEncoderUnavailableException ex)
            {
                // No WebP encoder on this system: keep the overlay (and the
                // annotations) so the user can save as PNG/JPEG instead.
                Log.Warn($"SnipWindow WebP save unavailable: {ex.Message}", GetType());
                ShowOverlayMessageBox(
                    ex.Message,
                    Properties.Resources.save_dialog_title,
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            Result = new EditResult
            {
                Outcome = EditOutcome.Saved,
                Selection = _selection,
                Annotations = _annoCanvas.Items.ToArray(),
                Result = built.Value.Bitmap,
                PngBytes = built.Value.Png,
                UnbeautifiedPngBytes = built.Value.UnbeautifiedPng,
                SavedPath = path,
            };
        }
        catch (Exception ex)
        {
            // Keep the overlay (selection + annotations) so the user can
            // retry, pick another path/format, or cancel explicitly; closing
            // here would silently discard the markup on a transient IO error.
            Log.Exception($"SnipWindow DoSaveAsync failed: {ex.Message}", ex, GetType());
            if (!_disposed)
            {
                ShowOverlayMessageBox(
                    string.IsNullOrWhiteSpace(ex.Message)
                        ? Properties.Resources.msg_failed
                        : ex.Message,
                    Properties.Resources.save_dialog_title,
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }

            return;
        }

        Close();
    }

    /// <summary>
    /// Composites the selection on the UI thread (RenderTargetBitmap only when
    /// annotations exist; otherwise a CroppedBitmap), then beautifies (when
    /// requested) and PNG-encodes on the thread pool. Full-res source is
    /// always used — OCR / translate / save must not see the overlay preview
    /// downsample. A beautification failure degrades to the un-beautified
    /// export with a warning; any other failure returns null and keeps the
    /// overlay (and its annotations) open instead of closing the session.
    /// </summary>
    /// <param name="includePng">Encode PNG bytes as well as the bitmap.</param>
    /// <param name="beautify">
    /// Apply export beautification when enabled. Only final outputs
    /// (confirm / copy / save, hence auto-save) pass true; OCR, image
    /// translate and pinning keep the exact selection pixels. When
    /// beautification is applied, the un-beautified PNG is encoded as
    /// well and returned alongside: screenshot history stores that
    /// original, never the beautified output.
    /// </param>
    private async Task<(BitmapSource Bitmap, byte[]? Png, byte[]? UnbeautifiedPng)?> BuildAndEncodeAsync(
        bool includePng = true,
        bool beautify = false)
    {
        if (_disposed || !_hasSelection || _exportBusy)
        {
            return null;
        }

        _exportBusy = true;
        Cursor = Cursors.Wait;
        try
        {
            if (_scrollController is { HasTiles: true } or { IsActive: true })
            {
                var stitched = await StitchScrollTilesForExportAsync().ConfigureAwait(true);
                if (stitched == null)
                {
                    return null;
                }
            }

            var bmp = BuildResultBitmap(_selection);
            BitmapSource? unbeautifiedBmp = null;
            if (beautify)
            {
                var options = BeautifyOptions.FromSettings(_settings);
                if (ExportBeautifier.ShouldApply(_settings.BeautifyEnabled, options))
                {
                    try
                    {
                        // Full-resolution render on the thread pool (frozen
                        // snapshot in, frozen bitmap out) instead of stalling
                        // the overlay UI thread on the shadow blur. Keep the
                        // original bitmap: history records it, not the
                        // beautified export.
                        var beautified = await ExportBeautifier.ApplyAsync(bmp, options)
                            .ConfigureAwait(true);
                        unbeautifiedBmp = bmp;
                        bmp = beautified;
                    }
                    catch (Exception ex)
                    {
                        // Degrade to the un-beautified export (annotations
                        // included) rather than failing the whole confirm /
                        // copy / save and discarding the markup. The user is
                        // told before the session ends.
                        Log.Exception(
                            $"SnipWindow beautify failed, exporting original: {ex.Message}",
                            ex,
                            GetType());
                        if (!_disposed)
                        {
                            ShowOverlayMessageBox(
                                $"{Properties.Resources.msg_beautify_failed_fallback}\n{ex.Message}",
                                Properties.Resources.opt_beautify_label,
                                System.Windows.MessageBoxButton.OK,
                                System.Windows.MessageBoxImage.Warning);
                        }
                    }
                }
            }

            if (_disposed)
            {
                return null;
            }

            // OCR / image translate read the bitmap directly (PaddleOCR), so
            // those callers pass includePng: false. Skipping the encode here
            // saves ~50–200 ms and one full-frame copy per capture. When
            // beautification was applied, the original is encoded too (for
            // screenshot history); both encodes snapshot on this thread and
            // then run in parallel on the thread pool.
            Task<byte[]>? pngTask = includePng ? PngEncoder.EncodeAsync(bmp) : null;
            Task<byte[]>? unbeautifiedTask = includePng && unbeautifiedBmp != null
                ? PngEncoder.EncodeAsync(unbeautifiedBmp)
                : null;
            byte[]? png = pngTask != null ? await pngTask.ConfigureAwait(true) : null;
            byte[]? unbeautifiedPng = unbeautifiedTask != null
                ? await unbeautifiedTask.ConfigureAwait(true)
                : null;
            return _disposed ? null : (bmp, png, unbeautifiedPng);
        }
        catch (Exception ex)
        {
            // Keep the overlay open with its selection and annotations so the
            // user can retry or cancel explicitly. Closing here (the old
            // behavior) discarded all markup on any export failure, and
            // reporting Cancelled hid that anything went wrong.
            Log.Exception($"SnipWindow BuildAndEncodeAsync failed: {ex.Message}", ex, GetType());
            if (!_disposed)
            {
                ShowOverlayMessageBox(
                    string.IsNullOrWhiteSpace(ex.Message)
                        ? Properties.Resources.msg_failed
                        : ex.Message,
                    Properties.Resources.msg_failed,
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }

            return null;
        }
        finally
        {
            _exportBusy = false;
            if (!_disposed)
            {
                Cursor = Cursors.Cross;
            }
        }
    }
}
