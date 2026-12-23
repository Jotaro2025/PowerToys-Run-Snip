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
    /// <summary>
    /// Starts a whole export operation (confirm/copy/save) under the
    /// single-flight guard. The guard is held until the operation's side
    /// effect (result / clipboard / file) has been applied, so no second
    /// export can interleave and an Esc cancel invalidates the generation
    /// before any late completion can apply its side effect.
    /// </summary>
    private bool TryBeginExport(out int generation)
    {
        generation = 0;
        if (_disposed || !_hasSelection || !_exportGuard.TryBegin(out generation))
        {
            return false;
        }

        Cursor = Cursors.Wait;
        return true;
    }

    private void EndExport(int generation)
    {
        _exportGuard.End(generation);
        if (!_disposed)
        {
            Cursor = Cursors.Cross;
        }
    }

    /// <summary>True while this export generation may still apply side effects.</summary>
    private bool IsExportCurrent(int generation)
        => !_disposed && _exportGuard.IsCurrent(generation);

    private async Task DoSaveAsync()
    {
        if (!TryBeginExport(out int generation))
        {
            return;
        }

        try
        {
            DismissSessionChild(restoreOverlay: false);
            var built = await BuildAndEncodeAsync(beautify: true, heldGeneration: generation)
                .ConfigureAwait(true);
            if (built == null || !IsExportCurrent(generation))
            {
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Properties.Resources.save_dialog_title,
                DefaultExt = PngEncoder.ExtensionFor(_settings.DefaultSaveFormat),
                FileName = ScreenshotFileSaver.BuildFileName(
                    _settings.FileNameTemplate,
                    built.Value.Bitmap.PixelWidth,
                    built.Value.Bitmap.PixelHeight,
                    PngEncoder.ExtensionFor(_settings.DefaultSaveFormat)),
                Filter = Properties.Resources.save_dialog_filter,
                FilterIndex = PngEncoder.SaveDialogFilterIndex(_settings.DefaultSaveFormat),
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog() != true || !IsExportCurrent(generation))
            {
                return;
            }

            var path = dialog.FileName;
            var format = PngEncoder.FormatFromPath(path);
            var token = _exportGuard.Token(generation);

            // Encode/write to a temp file in the same directory first, then
            // move it over the target only if the operation is still current:
            // an Esc cancel during a long encode/write must not leave a
            // (partial) file at the chosen path, and the move itself is
            // synchronous on this thread so cancel cannot race it.
            string tempPath = path + ".snip-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (format == ImageFileFormat.Png && built.Value.Png != null)
                {
                    await File.WriteAllBytesAsync(tempPath, built.Value.Png, token)
                        .ConfigureAwait(true);
                }
                else
                {
                    await PngEncoder.EncodeToFileAsync(
                        built.Value.Bitmap,
                        tempPath,
                        format,
                        _settings.JpegQuality,
                        token).ConfigureAwait(true);
                }

                if (!IsExportCurrent(generation))
                {
                    TryDeleteTempFile(tempPath);
                    return;
                }

                File.Move(tempPath, path, overwrite: true);
            }
            catch (WebPEncoderUnavailableException ex)
            {
                TryDeleteTempFile(tempPath);

                // No WebP encoder on this system: keep the overlay (and the
                // annotations) so the user can save as PNG/JPEG instead.
                Log.Warn($"SnipWindow WebP save unavailable: {ex.Message}", GetType());
                if (IsExportCurrent(generation))
                {
                    ShowOverlayMessageBox(
                        ex.Message,
                        Properties.Resources.save_dialog_title,
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                }

                return;
            }
            catch (Exception)
            {
                TryDeleteTempFile(tempPath);
                throw;
            }

            if (!IsExportCurrent(generation))
            {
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
        catch (OperationCanceledException)
        {
            // Esc/close cancelled the save; nothing was moved into place and
            // Result keeps the Cancelled value Cancel() set.
            return;
        }
        catch (Exception ex)
        {
            // Keep the overlay (selection + annotations) so the user can
            // retry, pick another path/format, or cancel explicitly; closing
            // here would silently discard the markup on a transient IO error.
            Log.Exception($"SnipWindow DoSaveAsync failed: {ex.Message}", ex, GetType());
            if (IsExportCurrent(generation))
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
        finally
        {
            EndExport(generation);
        }

        Close();
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"SnipWindow temp save cleanup failed for {path}: {ex.Message}", typeof(SnipWindow));
        }
    }

    /// <summary>
    /// Composites the selection on the UI thread into one materialized,
    /// frozen, selection-sized bitmap (see
    /// <see cref="SnipExportComposer.BuildResultBitmap"/>), then beautifies
    /// (when requested) and PNG-encodes on the thread pool. Because the
    /// selection is materialized once, beautify / PNG encode / clipboard all
    /// reuse that frozen bitmap instead of each cloning the (possibly whole
    /// virtual-desktop) source chain on the UI thread. Full-res source is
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
    /// <param name="heldGeneration">
    /// Export guard generation already held by the caller (confirm/copy/save
    /// hold it across their side effect); 0 acquires the guard for just this
    /// build+encode (OCR / translate / pin).
    /// </param>
    private async Task<(BitmapSource Bitmap, byte[]? Png, byte[]? UnbeautifiedPng)?> BuildAndEncodeAsync(
        bool includePng = true,
        bool beautify = false,
        int heldGeneration = 0)
    {
        int generation = heldGeneration;
        bool ownsGuard = false;
        if (generation == 0)
        {
            if (!TryBeginExport(out generation))
            {
                return null;
            }

            ownsGuard = true;
        }

        var token = _exportGuard.Token(generation);
        try
        {
            if (_scrollController is { HasTiles: true } or { IsActive: true })
            {
                var stitched = await StitchScrollTilesForExportAsync().ConfigureAwait(true);
                if (stitched == null || !IsExportCurrent(generation))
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
                        var beautified = await ExportBeautifier.ApplyAsync(bmp, options, token)
                            .ConfigureAwait(true);
                        unbeautifiedBmp = bmp;
                        bmp = beautified;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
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
                        if (IsExportCurrent(generation))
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

            if (!IsExportCurrent(generation))
            {
                return null;
            }

            // OCR / image translate / pin read the bitmap directly, so those
            // callers pass includePng: false. Skipping the encode here saves
            // ~50–200 ms and one full-frame copy per capture. When
            // beautification was applied, the original is encoded too (for
            // screenshot history); both encodes reuse the frozen bitmaps and
            // run in parallel on the thread pool.
            Task<byte[]>? pngTask = includePng ? PngEncoder.EncodeAsync(bmp, token) : null;
            Task<byte[]>? unbeautifiedTask = includePng && unbeautifiedBmp != null
                ? PngEncoder.EncodeAsync(unbeautifiedBmp, token)
                : null;
            byte[]? png = pngTask != null ? await pngTask.ConfigureAwait(true) : null;
            byte[]? unbeautifiedPng = unbeautifiedTask != null
                ? await unbeautifiedTask.ConfigureAwait(true)
                : null;
            return IsExportCurrent(generation) ? (bmp, png, unbeautifiedPng) : null;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by Esc/close: no message box, no result overwrite.
            return null;
        }
        catch (Exception ex)
        {
            // Keep the overlay open with its selection and annotations so the
            // user can retry or cancel explicitly. Closing here (the old
            // behavior) discarded all markup on any export failure, and
            // reporting Cancelled hid that anything went wrong.
            Log.Exception($"SnipWindow BuildAndEncodeAsync failed: {ex.Message}", ex, GetType());
            if (IsExportCurrent(generation))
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
            if (ownsGuard)
            {
                EndExport(generation);
            }
        }
    }
}
