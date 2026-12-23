// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Community.PowerToys.Run.Plugin.Snip;
using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

public sealed partial class ScrollCaptureController
{
    public async Task StopCapturingAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCaptureLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCaptureLoopAsync()
    {
        _active = false;
        _cts?.Cancel();
        try
        {
            await _captureLoop.ConfigureAwait(false);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>Show stopped hint (keep overlay) and raise CapturingStopped once.</summary>
    private async Task FinishCapturingUiAsync(bool autoStopped)
    {
        // Idempotent: loop finally / Stop may have already restored.
        if (_discarding)
        {
            return;
        }

        if (_tiles.Count > 0)
        {
            _stoppedPending = true;
            try
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_discarding)
                    {
                        return;
                    }

                    EnsureOverlayAttached();
                    _overlay.Visibility = Visibility.Visible;
                    if (_memoryCapReached)
                    {
                        _overlay.ShowMemoryCapStopped();
                    }
                    else if (_heightCapReached)
                    {
                        _overlay.ShowHeightCapStopped(_maxHeightPx);
                    }
                    else
                    {
                        _overlay.ShowManualStopped(_tiles.Count);
                    }

                    LayoutOverlay();
                });
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip scroll stopped-hint failed: {ex.Message}", ex, typeof(ScrollCaptureController));
            }

            if (autoStopped)
            {
                Log.Info(
                    $"Snip scroll auto-stopped — {_tiles.Count} tile(s), pending stitch"
                    + (_heightCapReached ? $" (height cap {_maxHeightPx}px)" : string.Empty),
                    typeof(ScrollCaptureController));
            }

            SnipVerbose.Scroll(autoStopped
                ? $"[scroll] auto-stopped — {_tiles.Count} tile(s), pending stitch"
                : $"[scroll] manually stopped — {_tiles.Count} tile(s), pending stitch");
        }
        else
        {
            _stoppedPending = false;
            HideOverlay();
            if (autoStopped)
            {
                Log.Warn(
                    "Snip scroll auto-stopped with 0 tiles (capture/wheel failed)",
                    typeof(ScrollCaptureController));
            }
        }

        await NotifyCapturingStoppedOnceAsync().ConfigureAwait(false);
    }

    /// <summary>One-shot stitch of stored tiles for confirm/save. WriteableBitmap is created on the UI STA.</summary>
    public async Task<WriteableBitmap?> StitchAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(true);
        try
        {
            await StopCaptureLoopAsync().ConfigureAwait(true);
            if (_discarding)
            {
                return null;
            }

            var stitched = await StitchStoppedTilesAsync().ConfigureAwait(true);
            return _discarding ? null : stitched;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<WriteableBitmap?> StitchStoppedTilesAsync()
    {
        _stitchingOverlayActive = true;
        _stoppedPending = false;
        WriteableBitmap? resultBitmap = null;
        bool streamingStarted = false;
        try
        {
            ShowOverlay();
            await ShowStitchingUiAsync().ConfigureAwait(true);

            if (_tiles.Count == 0)
            {
                SnipVerbose.Scroll("[scroll] stitch skipped — no tiles");
                return await _dispatcher.InvokeAsync(EmptyTile).Task.ConfigureAwait(true);
            }

            if (_tiles.Count == 1)
            {
                var only = _tiles[0];
                resultBitmap = await _dispatcher.InvokeAsync(only.ToWriteableBitmap).Task.ConfigureAwait(true);
            }
            else
            {
                var tilesCopy = OrderTilesForStitch(_tiles, _scrollUp);
                var alignmentsCopy = _alignments.Count == tilesCopy.Length - 1
                    ? OrderTilesForStitch(_alignments, _scrollUp)
                    : null;
                SnipVerbose.Scroll($"[scroll] stitching {tilesCopy.Length} raw tile(s) — cachedAlignments={alignmentsCopy != null}");

                // Stream tile rows straight into the destination bitmap and
                // release each tile as it is consumed. The old path held
                // retained tiles (≤256 MB) + a full stitch buffer + the
                // bitmap copy at once (~1 GB peak in the host process); now
                // the peak is tiles-remaining + bitmap and shrinks per tile.
                // Planning (alignment) still runs on the thread pool; each
                // tile copy is one dispatcher hop, which also yields the UI
                // between tiles.
                var plan = await Task.Run(
                    () => ScrollStitcher.PlanStitch(tilesCopy, alignmentsCopy))
                    .ConfigureAwait(true);
                resultBitmap = await _dispatcher.InvokeAsync(
                    () => new WriteableBitmap(
                        plan.Width,
                        plan.TotalHeight,
                        96,
                        96,
                        PixelFormats.Bgra32,
                        null)).Task.ConfigureAwait(true);
                streamingStarted = true;
                for (int i = 0; i < tilesCopy.Length; i++)
                {
                    if (_discarding)
                    {
                        resultBitmap = null;
                        break;
                    }

                    var tile = tilesCopy[i];
                    var offset = plan.Offsets[i];
                    var dest = resultBitmap;
                    await _dispatcher.InvokeAsync(
                        () => ScrollStitcher.CopyTileRowsToWriteableBitmap(tile, offset, dest))
                        .Task.ConfigureAwait(true);

                    // Consumed: release now instead of at DisposeTiles so the
                    // retained set shrinks while the bitmap grows.
                    tile.Dispose();
                }

                SnipVerbose.Scroll($"[scroll] stitch complete — {tilesCopy.Length} tiles → h={resultBitmap?.PixelHeight} truncated={plan.Truncated}");
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll stitch failed: {ex.Message}", ex, typeof(ScrollCaptureController));

            // Once streaming has consumed (disposed) tiles, the first-tile
            // fallback is no longer available; planning/allocation failures
            // happen before that and still fall back. A streaming failure
            // reports null instead of a blank capture-sized bitmap: the
            // caller must keep the overlay (and tell the user) rather than
            // export an empty image as if the stitch had succeeded.
            if (!streamingStarted && _tiles.Count > 0)
            {
                var fallback = _tiles[0];
                resultBitmap = await _dispatcher.InvokeAsync(fallback.ToWriteableBitmap).Task.ConfigureAwait(true);
            }
            else
            {
                resultBitmap = null;
            }
        }
        finally
        {
            _stitchingOverlayActive = false;
            HideOverlay();
            DisposeTiles();
        }

        return resultBitmap;
    }

    public void Cancel() => SafeFireAndForget.Run(() => CancelAsync(), "ScrollCaptureController.CancelAsync", typeof(ScrollCaptureController));

    public async Task CancelAsync()
    {
        _discarding = true;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCaptureLoopAsync().ConfigureAwait(false);
            _stoppedPending = false;
            await _dispatcher.InvokeAsync(() =>
            {
                RestoreAfterScrollSession();
                HideOverlay();
            });
            await InvokeCancelledAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll cancel failed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
        finally
        {
            // The capture task has drained even if dispatcher teardown failed.
            DisposeTiles();
            _lifecycle.Release();
        }
    }

    private async Task<ScrollTilePixels?> CaptureOnceSafeAsync()
    {
        try
        {
            Interlocked.Exchange(ref _captureBusy, 1);

            // Capture + copy to managed BGRA on the thread pool — no WriteableBitmap yet.
            return await Task.Run(CaptureTilePixelsCore).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll capture failed: {ex.Message}", ex, typeof(ScrollCaptureController));
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _captureBusy, 0);
        }
    }

    /// <summary>
    /// Probe underlay WinRT/PrintWindow once before <see cref="Begin"/> so the overlay UI
    /// can keep the frozen selection preview when window capture will be used (#100 + 白屏).
    /// Safe to call multiple times; subsequent calls return the cached result.
    /// </summary>
    public bool ProbeWindowCapture()
    {
        EnsureWindowCaptureProbed();
        return _preferWindowCapture;
    }

    /// <summary>
    /// When true, StartScrollCapture must keep the frozen screenshot (no Opacity=0 / Collapsed)
    /// and must not rely on a SetWindowRgn hole for live content — the hole shows blank while
    /// the Topmost overlay stays visible on the window-capture path.
    /// </summary>
    internal static bool ShouldKeepFrozenScrollPreview(bool preferWindowCapture) => preferWindowCapture;

    private void EnsureWindowCaptureProbed()
    {
        if (_windowCaptureProbed)
        {
            return;
        }

        _windowCaptureProbed = true;
        _preferWindowCapture = false;
        _windowCaptureHwnd = IntPtr.Zero;
        _windowCaptureFailStreak = 0;
        if (_overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int cx = _captureRect.X + (_captureRect.Width / 2);
            int cy = _captureRect.Y + (_captureRect.Height / 2);
            IntPtr hwnd = ScrollWindowCapture.ResolveUnderlayTopLevel(cx, cy, _overlayHwnd);
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            // Probe one frame; reject blank / undersized. Do not hide overlay for the probe.
            if (!ScrollWindowCapture.TryCaptureRect(
                    hwnd,
                    _captureRect.X,
                    _captureRect.Y,
                    _captureRect.Width,
                    _captureRect.Height,
                    out CapturedFrame? probe)
                || probe == null)
            {
                return;
            }

            probe.Dispose();
            _windowCaptureHwnd = hwnd;
            _preferWindowCapture = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip scroll window-capture probe failed: {ex.Message}", typeof(ScrollCaptureController));
            _preferWindowCapture = false;
            _windowCaptureHwnd = IntPtr.Zero;
        }
    }

    private ScrollTilePixels? CaptureTilePixelsCore()
    {
        if (_preferWindowCapture && _windowCaptureHwnd != IntPtr.Zero)
        {
            if (ScrollWindowCapture.TryCaptureRect(
                    _windowCaptureHwnd,
                    _captureRect.X,
                    _captureRect.Y,
                    _captureRect.Width,
                    _captureRect.Height,
                    out CapturedFrame? windowFrame)
                && windowFrame != null)
            {
                _windowCaptureFailStreak = 0;
                return windowFrame.ToOwnedPixels();
            }

            _windowCaptureFailStreak++;
            Log.Warn(
                $"Snip scroll window-capture tile failed (streak={_windowCaptureFailStreak})",
                typeof(ScrollCaptureController));
            if (_windowCaptureFailStreak >= 2)
            {
                _preferWindowCapture = false;

                // Switch to hide+BitBlt for the rest of the session.
                try
                {
                    BeginSessionOverlayHide();
                    Log.Info(
                        "Snip scroll: falling back to session SW_HIDE + BitBlt after window-capture failures",
                        typeof(ScrollCaptureController));
                }
                catch (Exception ex)
                {
                    Log.Warn($"Snip scroll fallback hide failed: {ex.Message}", typeof(ScrollCaptureController));
                }
            }
        }

        using var frame = _capture.CaptureScreenRectPixels(
            _captureRect.X,
            _captureRect.Y,
            _captureRect.Width,
            _captureRect.Height);
        return frame.ToOwnedPixels();
    }

    private WriteableBitmap EmptyTile()
    {
        return new WriteableBitmap(
            Math.Max(1, _captureRect.Width),
            Math.Max(1, _captureRect.Height),
            96,
            96,
            PixelFormats.Bgra32,
            null);
    }

    private void DisposeTiles()
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            _tiles[i]?.Dispose();
        }

        _tiles.Clear();
        _retainedBytes = 0;
        _alignments.Clear();
        _stoppedPending = false;
    }

    private async Task ShowStitchingUiAsync()
    {
        await _dispatcher.InvokeAsync(() =>
        {
            EnsureOverlayAttached();
            _overlay.Visibility = Visibility.Visible;
            _overlay.ShowStitchingInProgress();
            LayoutOverlay();
        });
        await _dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(32).ConfigureAwait(true);
    }

    private void EnsureOverlayAttached()
    {
        if (_overlay.Parent is null)
        {
            _overlayHost.Children.Add(_overlay);
            Panel.SetZIndex(_overlay, 40);
        }
    }

    private void ShowOverlay()
    {
        try
        {
            _dispatcher.Invoke(() =>
            {
                EnsureOverlayAttached();
                _overlay.Visibility = Visibility.Visible;
                LayoutOverlay();
                if (!_stitchingOverlayActive && _active)
                {
                    _overlay.ShowManualCapturing(_tiles.Count);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll show overlay failed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
    }

    private void HideOverlay()
    {
        try
        {
            _dispatcher.Invoke(() =>
            {
                _overlay.Visibility = Visibility.Collapsed;
                if (_overlay.Parent is Panel p)
                {
                    p.Children.Remove(_overlay);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll hide overlay failed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
    }

    private void PostToOverlay(Action action)
    {
        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (!_active && !_stitchingOverlayActive && !_stoppedPending)
                {
                    return;
                }

                action();
            }
            catch (Exception ex)
            {
                SnipVerbose.Scroll($"[scroll] overlay update skipped: {ex.Message}");
            }
        });
    }

    private void NotifyLatestTileCaptured(ScrollTilePixels tile)
    {
        if (!_preferWindowCapture || tile == null)
        {
            return;
        }

        var handler = LatestTileCaptured;
        if (handler == null)
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            if (!_discarding)
            {
                handler(tile);
            }
        });
    }

    private async Task NotifyCapturingStoppedOnceAsync()
    {
        if (Interlocked.Exchange(ref _stopNotified, 1) != 0)
        {
            return;
        }

        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_discarding)
                {
                    CapturingStopped?.Invoke(_tiles.Count);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll CapturingStopped callback failed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
    }

    private async Task InvokeCancelledAsync()
    {
        try
        {
            await _dispatcher.InvokeAsync(() => Cancelled?.Invoke());
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll Cancelled callback failed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
    }

    private void LayoutOverlay()
    {
        try
        {
            double hostW = _overlayHost.ActualWidth;
            if (hostW <= 0 && _overlayHost is FrameworkElement fe)
            {
                hostW = fe.Width;
            }

            _overlay.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var sz = _overlay.DesiredSize;
            if (OverlayArea is Rect area && area.Width > 0)
            {
                Canvas.SetLeft(_overlay, Math.Max(area.X + 8, area.X + (area.Width / 2) - (sz.Width / 2)));
                Canvas.SetTop(_overlay, area.Y + 24);
                return;
            }

            Canvas.SetLeft(_overlay, Math.Max(8, (hostW / 2) - (sz.Width / 2)));
            Canvas.SetTop(_overlay, 24);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll layout overlay failed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
    }
}
