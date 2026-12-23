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
    //  Output
    // -----------------------------------------------------------------------------------
    private void Cancel()
    {
        // Invalidate any in-flight export first: after Esc its late
        // completion must not write the clipboard/file or replace the
        // Cancelled result set below.
        _exportGuard.Invalidate();
        DismissSessionChild(restoreOverlay: false);
        CancelGifSessionDiscard();
        try
        {
            DetachScrollController(_scrollController);
            _scrollController?.Cancel();
        }
        catch (Exception ex)
        {
            // Best-effort; keep going with teardown.
            Log.Exception($"SnipWindow scroll cancel failed: {ex.Message}", ex, GetType());
        }

        _scrollController = null;
        ClearScrollCaptureHole();
        Result = new EditResult { Outcome = EditOutcome.Cancelled };
        Close();
    }

    /// <summary>
    /// Renders the selection plus annotations into a fresh frozen bitmap
    /// whose size equals the selection's size in physical pixels, materialized
    /// once so beautify/PNG/clipboard reuse it without cloning the source.
    /// </summary>
    private BitmapSource BuildResultBitmap(Rect selection)
        => SnipExportComposer.BuildResultBitmap(
            _source!,
            _annoCanvas,
            selection,
            _dpiScale,
            _imageRect.IsEmpty ? default : new Point(_imageRect.X, _imageRect.Y));

    private async Task DoConfirmAsync()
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

            Result = new EditResult
            {
                Outcome = EditOutcome.Confirmed,
                Selection = _selection,
                Annotations = _annoCanvas.Items.ToArray(),
                Result = built.Value.Bitmap,
                PngBytes = built.Value.Png,
                UnbeautifiedPngBytes = built.Value.UnbeautifiedPng,
            };
        }
        catch (Exception ex)
        {
            // Keep the overlay (and annotations) so the user can retry or
            // cancel; BuildAndEncodeAsync already reports its own failures.
            Log.Exception($"SnipWindow DoConfirmAsync failed: {ex.Message}", ex, GetType());
            return;
        }
        finally
        {
            EndExport(generation);
        }

        Close();
    }

    private async Task DoCopyAsync()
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

            // CopyPixels / DIB build off the UI thread for large frames. The
            // guard token is checked again inside CopyBitmapAsync right
            // before the clipboard is written, so an Esc cancel during the
            // build cannot leave the image on the clipboard.
            bool copied = await ClipboardService.CopyBitmapAsync(
                built.Value.Bitmap,
                built.Value.Png,
                _exportGuard.Token(generation)).ConfigureAwait(true);
            if (!IsExportCurrent(generation))
            {
                return;
            }

            if (!copied)
            {
                // Clipboard held by another app past the retry window:
                // keep the overlay (and annotations) so the user can retry
                // instead of closing as if the copy had succeeded.
                ShowOverlayMessageBox(
                    Properties.Resources.ocr_copy_failed,
                    Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            Result = new EditResult
            {
                Outcome = EditOutcome.Copied,
                Selection = _selection,
                Annotations = _annoCanvas.Items.ToArray(),
                Result = built.Value.Bitmap,
                PngBytes = built.Value.Png,
                UnbeautifiedPngBytes = built.Value.UnbeautifiedPng,
            };
        }
        catch (OperationCanceledException)
        {
            // Esc/close cancelled the copy before the clipboard write.
            return;
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow DoCopyAsync failed: {ex.Message}", ex, GetType());
            if (!IsExportCurrent(generation))
            {
                return;
            }

            // Keep the overlay for a retry and leave Result unset: a
            // pre-set Cancelled here would be read as the session
            // outcome if the window then closed without an explicit
            // Cancel/confirm overwriting it.
            ShowOverlayMessageBox(
                Properties.Resources.ocr_copy_failed,
                Title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            EndExport(generation);
        }

        Close();
    }

    /// <summary>
    /// Opens OCR on the current selection without ending the snip session.
    /// The overlay is hidden until the result window closes, then restored.
    /// </summary>
    private async Task DoExtractTextAsync()
    {
        try
        {
            if (!_hasSelection || _sessionChild != null || ExportBusy)
            {
                return;
            }

            // PaddleOCR reads the bitmap directly; skip the PNG encode.
            var built = await BuildAndEncodeAsync(includePng: false)
                .ConfigureAwait(true);
            if (built == null)
            {
                return;
            }

            if (_disposed)
            {
                return;
            }

            var bitmap = FreezeForHostThread(built.Value.Bitmap);
            var png = built.Value.Png;
            OpenSessionWindow(() => new OcrResultWindow(bitmap, png, _settings));
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow DoExtractTextAsync failed: {ex.Message}", ex, GetType());
            RestoreOverlayAfterChild();
        }
    }

    /// <summary>
    /// Opens image translate without ending the snip session. Misconfiguration
    /// keeps the overlay visible with a warning (same as before).
    /// </summary>
    private async Task DoTranslateImageAsync()
    {
        try
        {
            if (!_hasSelection || _sessionChild != null || ExportBusy)
            {
                return;
            }

            var error = TranslatorFactory.Validate(_settings);
            if (error != null)
            {
                ShowOverlayMessageBox(
                    error,
                    Properties.Resources.tip_translate,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // PaddleOCR reads the bitmap directly; skip the PNG encode.
            var built = await BuildAndEncodeAsync(includePng: false)
                .ConfigureAwait(true);
            if (built == null)
            {
                return;
            }

            if (_disposed)
            {
                return;
            }

            var bitmap = FreezeForHostThread(built.Value.Bitmap);
            var png = built.Value.Png;
            OpenSessionWindow(() => new TranslateResultWindow(bitmap, png, _settings));
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow DoTranslateImageAsync failed: {ex.Message}", ex, GetType());
            RestoreOverlayAfterChild();
        }
    }

    /// <summary>
    /// Shows a MessageBox owned by this overlay while briefly clearing
    /// <see cref="Window.Topmost"/> so the dialog is not hidden behind the
    /// fullscreen snip window.
    /// </summary>
    private MessageBoxResult ShowOverlayMessageBox(
        string message,
        string caption,
        MessageBoxButton button,
        MessageBoxImage icon)
    {
        var wasTopmost = Topmost;
        try
        {
            Topmost = false;
            return MessageBox.Show(this, message, caption, button, icon);
        }
        finally
        {
            Topmost = wasTopmost;
        }
    }

    /// <summary>
    /// Pins the current selection as a floating topmost image and keeps the overlay
    /// so the user can annotate or pin again.
    /// </summary>
    private async Task DoPinAsync()
    {
        if (!_hasSelection || _sessionChild != null || ExportBusy)
        {
            return;
        }

        PinImageWindow? pin = null;
        try
        {
            // Pinning shows the bitmap directly; encoding a PNG here would
            // be a full extra encode whose bytes nobody reads.
            var built = await BuildAndEncodeAsync(includePng: false).ConfigureAwait(true);
            if (built == null || _disposed)
            {
                return;
            }

            // Drop overlay topmost briefly so the new pin is not covered, then
            // re-assert both; pin stays alive independently of the snip session.
            Topmost = false;
            pin = new PinImageWindow(built.Value.Bitmap, _settings);
            pin.Show();
            pin.Activate();
            Topmost = true;
            pin.Topmost = true;
            pin.Activate();
        }
        catch (Exception ex)
        {
            Topmost = true;
            Log.Exception($"SnipWindow DoPinAsync failed: {ex.Message}", ex, GetType());
            try
            {
                // Release the pin-budget registration of a half-shown pin.
                pin?.Close();
            }
            catch (Exception)
            {
                // Keep the original failure.
            }
        }
    }

    /// <summary>
    /// Opens an OCR / translate result window for this session on PowerToys Run's
    /// WPF dispatcher when available. Those dialogs create TextBoxes after the
    /// pipeline finishes; doing that on the snip capture STA applies the host's
    /// application-level styles from another thread, which throws VerifyAccess while
    /// a style setter seals a host-owned Freezable ("The calling thread cannot access
    /// this object"). Same rule as <see cref="SnipController.ShowSettingsWindow"/>.
    /// </summary>
    private void OpenSessionWindow(Func<Window> create)
    {
        ArgumentNullException.ThrowIfNull(create);

        var host = System.Windows.Application.Current?.Dispatcher;
        if (host == null || host.Thread == Thread.CurrentThread)
        {
            Log.Info("Snip session window: created on the snip STA (no host dispatcher).", GetType());
            OpenSessionChild(create());
            return;
        }

        if (_sessionChild != null || _hiddenForSessionChild)
        {
            return;
        }

        Log.Info("Snip session window: created on the PowerToys Run dispatcher.", GetType());

        _hiddenForSessionChild = true;
        try
        {
            Hide();
            host.BeginInvoke(
                new Action(() => ShowSessionChildOnHost(create)),
                DispatcherPriority.Normal);
        }
        catch (Exception ex)
        {
            // Hide/BeginInvoke failed (e.g. host dispatcher shutting down):
            // bring the overlay back instead of leaving it hidden with no child.
            Log.Exception($"Snip session window dispatch failed: {ex.Message}", ex, GetType());
            RestoreOverlayAfterChild();
        }
    }

    /// <summary>
    /// Runs on the host dispatcher: creates, shows and activates the session
    /// child. Any failure clears the child reference and restores the overlay
    /// on the snip STA instead of escaping as an unhandled Dispatcher exception
    /// with the overlay left hidden.
    /// </summary>
    private void ShowSessionChildOnHost(Func<Window> create)
    {
        if (!_hiddenForSessionChild)
        {
            // The session ended (save / cancel) while this callback was queued.
            return;
        }

        Window? child = null;
        try
        {
            child = create();
            _sessionChild = child;
            child.Closed += (sender, e) =>
            {
                if (ReferenceEquals(_sessionChild, sender))
                {
                    _sessionChild = null;
                }

                // Runs on the host dispatcher; the overlay belongs to the snip STA.
                QueueRestoreOverlayAfterChild();
            };

            child.Show();
            child.Activate();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip session window show failed: {ex.Message}", ex, GetType());
            if (child != null && ReferenceEquals(_sessionChild, child))
            {
                _sessionChild = null;
            }

            if (child != null)
            {
                CloseSessionChild(child);
            }

            QueueRestoreOverlayAfterChild();
        }
    }

    private void QueueRestoreOverlayAfterChild()
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(RestoreOverlayAfterChild));
        }
        catch (Exception ex)
        {
            // Snip STA dispatcher already shutting down: nothing to restore to.
            Log.Exception($"SnipWindow queue restore overlay failed: {ex.Message}", ex, GetType());
        }
    }

    /// <summary>
    /// The result windows run on PowerToys Run's dispatcher, so the capture bitmap they
    /// receive must be frozen: it was created on the snip STA, and even reading
    /// <c>IsFrozen</c> from another thread throws VerifyAccess. MaterializeFrozen copies
    /// the pixels (never freezes the editor's live WriteableBitmap) and freezes the copy,
    /// so this must run here, on the owning thread.
    /// </summary>
    private static BitmapSource FreezeForHostThread(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return bitmap.IsFrozen ? bitmap : BitmapPreview.MaterializeFrozen(bitmap);
    }

    /// <summary>
    /// Hides the fullscreen overlay and shows a modeless child on this same
    /// dispatcher; when the child closes, the overlay is shown again (same
    /// capture / selection / annotations). A Show/Activate failure clears the
    /// child reference and restores the overlay so later OCR/translate
    /// attempts are not blocked by a never-shown child.
    /// </summary>
    private void OpenSessionChild(Window child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (_sessionChild != null)
        {
            return;
        }

        _sessionChild = child;
        child.Closed += OnSessionChildClosed;
        _hiddenForSessionChild = true;
        try
        {
            Hide();
            child.Show();
            child.Activate();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip session window show failed: {ex.Message}", ex, GetType());
            if (ReferenceEquals(_sessionChild, child))
            {
                _sessionChild = null;
            }

            child.Closed -= OnSessionChildClosed;
            CloseSessionChild(child);
            RestoreOverlayAfterChild();
        }
    }

    private void OnSessionChildClosed(object? sender, EventArgs e)
    {
        if (sender is Window w)
        {
            w.Closed -= OnSessionChildClosed;
        }

        if (ReferenceEquals(_sessionChild, sender))
        {
            _sessionChild = null;
        }

        RestoreOverlayAfterChild();
    }

    private void RestoreOverlayAfterChild()
    {
        if (!_hiddenForSessionChild || _disposed)
        {
            return;
        }

        try
        {
            Show();
            Activate();
            Topmost = true;

            // Clear only after the overlay is actually back: on failure the
            // flag stays set so a later restore attempt can retry instead of
            // leaving the overlay hidden with no record of why.
            _hiddenForSessionChild = false;
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow restore overlay failed: {ex.Message}", ex, GetType());
        }
    }

    /// <summary>
    /// Closes any OCR/translate child. When <paramref name="restoreOverlay"/> is
    /// false (session ending), the overlay is not shown again.
    /// </summary>
    private void DismissSessionChild(bool restoreOverlay)
    {
        var child = _sessionChild;
        if (child == null)
        {
            if (!restoreOverlay)
            {
                _hiddenForSessionChild = false;
            }

            return;
        }

        _sessionChild = null;

        // For a host-dispatcher child this unsubscribes a handler that was
        // never added (its Closed handler is the lambda in
        // ShowSessionChildOnHost); event add/remove does not VerifyAccess.
        child.Closed -= OnSessionChildClosed;

        // Clear the flag before closing: a host-dispatcher child fires Closed
        // asynchronously and its handler marshals RestoreOverlayAfterChild back here.
        if (!restoreOverlay)
        {
            _hiddenForSessionChild = false;
        }

        CloseSessionChild(child);

        if (restoreOverlay)
        {
            RestoreOverlayAfterChild();
        }
    }

    private static void CloseSessionChild(Window child)
    {
        try
        {
            if (!child.Dispatcher.CheckAccess())
            {
                child.Dispatcher.BeginInvoke(new Action(() => CloseSessionChild(child)));
                return;
            }

            child.Close();
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow dismiss session child failed: {ex.Message}", ex, typeof(SnipWindow));
        }
    }
}
