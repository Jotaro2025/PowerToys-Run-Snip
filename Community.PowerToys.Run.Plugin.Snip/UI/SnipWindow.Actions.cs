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
    /// Renders the selection plus annotations into a fresh bitmap whose size
    /// equals the selection's size in physical pixels.
    /// With no annotations, returns a <see cref="CroppedBitmap"/> only (no
    /// <see cref="RenderTargetBitmap"/> round-trip).
    /// </summary>
    private BitmapSource BuildResultBitmap(Rect selection)
        => SnipExportComposer.BuildResultBitmap(_source!, _annoCanvas, selection, _dpiScale);

    private async Task DoConfirmAsync()
    {
        DismissSessionChild(restoreOverlay: false);
        var built = await BuildAndEncodeAsync().ConfigureAwait(true);
        if (built == null)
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
        };
        Close();
    }

    private async Task DoCopyAsync()
    {
        DismissSessionChild(restoreOverlay: false);
        var built = await BuildAndEncodeAsync().ConfigureAwait(true);
        if (built == null)
        {
            return;
        }

        try
        {
            // CopyPixels / DIB build off the UI thread for large frames.
            await ClipboardService.CopyBitmapAsync(built.Value.Bitmap, built.Value.Png).ConfigureAwait(true);
            Result = new EditResult
            {
                Outcome = EditOutcome.Copied,
                Selection = _selection,
                Annotations = _annoCanvas.Items.ToArray(),
                Result = built.Value.Bitmap,
                PngBytes = built.Value.Png,
            };
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow DoCopyAsync failed: {ex.Message}", ex, GetType());
            Result ??= new EditResult { Outcome = EditOutcome.Cancelled };
        }

        Close();
    }

    /// <summary>
    /// Opens OCR on the current selection without ending the snip session.
    /// The overlay is hidden until the result window closes, then restored.
    /// </summary>
    private async Task DoExtractTextAsync()
    {
        if (!_hasSelection || _sessionChild != null || _exportBusy)
        {
            return;
        }

        if (!EnsureOcrAssetsReady())
        {
            return;
        }

        try
        {
            // Only Windows OCR needs the encoded PNG (it decodes internally);
            // PaddleOCR reads the bitmap and WeChat OCR now writes a BMP.
            var built = await BuildAndEncodeAsync(includePng: OcrService.ResolveEngine(_settings) == OcrEngineKind.Windows)
                .ConfigureAwait(true);
            if (built == null)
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
        if (!_hasSelection || _sessionChild != null || _exportBusy)
        {
            return;
        }

        bool directVision = _settings.DirectImageTranslate && TranslatorFactory.SupportsDirectImageTranslate(_settings);
        if (!directVision && !EnsureOcrAssetsReady())
        {
            return;
        }

        if (!EnsureHyMtModelReady())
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

        try
        {
            // Direct multimodal API and Windows OCR need the encoded PNG;
            // PaddleOCR reads the bitmap and WeChat OCR now writes a BMP.
            bool needPng = directVision || OcrService.ResolveEngine(_settings) == OcrEngineKind.Windows;
            var built = await BuildAndEncodeAsync(includePng: needPng)
                .ConfigureAwait(true);
            if (built == null)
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
    /// Ensures WeChat OCR assets are present (plugin <c>wco_data</c> or LocalAppData
    /// cache). Slim packages prompt to download ~61 MB from the WeChatOcr NuGet package.
    /// </summary>
    private bool EnsureOcrAssetsReady()
    {
        // Windows OCR (explicit, Auto without WeChat assets, or any non-x64 process) needs no download.
        if (OcrService.ResolveEngine(_settings) != OcrEngineKind.WeChat
            || WeChatOcrService.IsOcrComponentAvailable())
        {
            return true;
        }

        var answer = ShowOverlayMessageBox(
            Properties.Resources.ocr_download_prompt,
            Properties.Resources.tip_ocr,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            ShowOverlayMessageBox(
                Properties.Resources.ocr_err_need_install,
                Properties.Resources.tip_ocr,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        var (ok, path, downloadError) = RunWithOverlayNotTopmost(
            () => OcrAssetsDownloadDialog.ShowDialogAndDownload(owner: this));
        if (!ok || string.IsNullOrWhiteSpace(path))
        {
            ShowOverlayMessageBox(
                downloadError ?? Properties.Resources.ocr_err_download_network,
                Properties.Resources.ocr_download_title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        return WeChatOcrService.IsOcrComponentAvailable();
    }

    /// <summary>
    /// When HyMT2Sharp is selected and no usable GGUF is configured, offer to
    /// download the recommended 2Bit model into LocalAppData and fill the path.
    /// </summary>
    private bool EnsureHyMtModelReady()
    {
        if (_settings.TranslatorProvider != TranslatorProvider.HyMT2Sharp)
        {
            return true;
        }

        var resolved = HyMtModelDownloader.ResolveGgufPath(_settings);
        if (resolved != null)
        {
            _settings.HyMtGgufPath = resolved;
            return true;
        }

        var answer = ShowOverlayMessageBox(
            Properties.Resources.tr_download_prompt,
            Properties.Resources.tip_translate,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            ShowOverlayMessageBox(
                Properties.Resources.tr_err_gguf_path,
                Properties.Resources.tip_translate,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        var (ok, path, downloadError) = RunWithOverlayNotTopmost(
            () => HyMtModelDownloadDialog.ShowDialogAndDownload(
                owner: this,
                customDownloadUrl: _settings.HyMtCustomDownloadUrl));
        if (!ok || string.IsNullOrWhiteSpace(path))
        {
            ShowOverlayMessageBox(
                downloadError ?? Properties.Resources.tr_err_download_network,
                Properties.Resources.tr_download_title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        _settings.HyMtGgufPath = path;
        HyMtGgufPathPersister.Persist(path);
        return true;
    }

    /// <summary>
    /// Shows a MessageBox owned by this overlay while briefly clearing
    /// <see cref="Window.Topmost"/> so the dialog is not hidden behind the
    /// fullscreen snip window (slim OCR / HyMT download prompts).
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
    /// Runs <paramref name="action"/> with overlay Topmost cleared so owned
    /// modal download dialogs stay visible above the snip chrome.
    /// </summary>
    private T RunWithOverlayNotTopmost<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var wasTopmost = Topmost;
        try
        {
            Topmost = false;
            return action();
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
        if (!_hasSelection || _sessionChild != null || _exportBusy)
        {
            return;
        }

        try
        {
            var built = await BuildAndEncodeAsync().ConfigureAwait(true);
            if (built == null)
            {
                return;
            }

            // Drop overlay topmost briefly so the new pin is not covered, then
            // re-assert both; pin stays alive independently of the snip session.
            Topmost = false;
            var pin = new PinImageWindow(built.Value.Bitmap);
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
        Hide();

        host.BeginInvoke(
            new Action(() =>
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
                }
                catch (Exception ex)
                {
                    Log.Exception($"Snip session window create failed: {ex.Message}", ex, GetType());
                }

                if (child == null)
                {
                    Dispatcher.BeginInvoke(new Action(RestoreOverlayAfterChild));
                    return;
                }

                _sessionChild = child;
                child.Closed += (sender, e) =>
                {
                    if (ReferenceEquals(_sessionChild, sender))
                    {
                        _sessionChild = null;
                    }

                    // Runs on the host dispatcher; the overlay belongs to the snip STA.
                    Dispatcher.BeginInvoke(new Action(RestoreOverlayAfterChild));
                };

                child.Show();
                child.Activate();
            }),
            DispatcherPriority.Normal);
    }

    /// <summary>
    /// Hides the fullscreen overlay and shows a modeless child; when the child
    /// closes, the overlay is shown again (same capture / selection / annotations).
    /// </summary>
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
        Hide();
        child.Show();
        child.Activate();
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

        _hiddenForSessionChild = false;
        try
        {
            Show();
            Activate();
            Topmost = true;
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
        if (!child.Dispatcher.CheckAccess())
        {
            child.Dispatcher.BeginInvoke(new Action(() => CloseSessionChild(child)));
            return;
        }

        try
        {
            child.Close();
        }
        catch (Exception ex)
        {
            Log.Exception($"SnipWindow dismiss session child failed: {ex.Message}", ex, typeof(SnipWindow));
        }
    }
}
