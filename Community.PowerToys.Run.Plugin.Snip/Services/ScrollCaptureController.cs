// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// Adapted from LdotJdot/TDS (MIT) ScrollCaptureController for WPF/Snip.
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

/// <summary>
/// Automatic scroll-capture loop: capture tile → SendWheel at selection center → delay → repeat.
/// Stitching happens once on confirm/save via <see cref="ScrollStitcher"/>.
/// Auto-stops after consecutive near-identical tiles (page reached the end).
/// </summary>
public sealed partial class ScrollCaptureController
{
    /// <summary>Stop when this many consecutive full-duplicate tiles are seen.</summary>
    internal const int ConsecutiveDuplicateStopThreshold = 4;

    /// <summary>Ignore duplicate streak until this many wheels have succeeded (Edge settle).</summary>
    internal const int MinSuccessfulWheelsBeforeDuplicateStop = 5;

    /// <summary>Extra settle after wheel before capture for the first few tiles (ms).</summary>
    internal const int EarlyTileExtraSettleMs = 250;

    /// <summary>Floor for the adaptive settle trim once scrolling is stable (ms).</summary>
    internal const int MinStableScrollIntervalMs = 120;

    /// <summary>Stop when this many consecutive wheel deliveries fail (no underlay HWND).</summary>
    internal const int ConsecutiveWheelFailStopThreshold = 5;

    /// <summary>Budget for retained raw tiles, independent of the stitched-output limit.</summary>
    internal const long DefaultCaptureBudgetBytes = 256L * 1024 * 1024;

    private readonly ICaptureService _capture;
    private readonly Panel _overlayHost;
    private readonly ScrollHintOverlay _overlay;
    private readonly ScrollWheelDriver _wheelDriver;
    private readonly Int32Rect _captureRect;
    private readonly IntPtr _overlayHwnd;
    private readonly int _maxTiles;
    private readonly int _scrollIntervalMs;
    private readonly int _stepsPerTick;
    private readonly bool _scrollUp;
    private readonly Dispatcher _dispatcher;
    private readonly long _captureBudgetBytes;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private readonly List<ScrollTilePixels> _tiles = new();
    private readonly List<ScrollStitcher.TileAlignment> _alignments = new();
    private CancellationTokenSource? _cts;
    private volatile bool _active;
    private volatile bool _discarding;
    private Task _captureLoop = Task.CompletedTask;
    private long _retainedBytes;
    private bool _memoryCapReached;
    private int _captureBusy;
    private bool _stitchingOverlayActive;
    private bool _stoppedPending;
    private int _stopNotified;
    private bool _heightCapReached;
    private int _maxHeightPx;
    private volatile bool _paused;
    private ScrollCaptureStopGuard? _stopGuard;
    private bool _sessionOverlayHidden;
    private bool _pointerHoldStarted;
    private IntPtr _windowCaptureHwnd;
    private bool _preferWindowCapture;
    private int _windowCaptureFailStreak;
    private bool _windowCaptureProbed;

    public event Action<int>? CapturingStopped;

    internal event Action<ScrollTilePixels>? LatestTileCaptured;

    public event Action? Cancelled;

    public bool IsActive => _active;

    public int TileCount => _tiles.Count;

    public bool HasTiles => _tiles.Count > 0;

    /// <summary>True after capture stopped (manual/auto) while tiles are kept for stitch.</summary>
    public bool IsStoppedPending => _stoppedPending && _tiles.Count > 0;

    /// <summary>True when capture auto-stopped because the projected stitched height hit the cap.</summary>
    public bool HeightCapReached => _heightCapReached;

    public bool MemoryCapReached => _memoryCapReached;

    internal long RetainedBytes => Interlocked.Read(ref _retainedBytes);

    /// <summary>True when this session scrolls content upward (tiles are reversed before stitch).</summary>
    public bool ScrollUp => _scrollUp;

    /// <summary>True while capture is paused because the cursor left the selection.</summary>
    public bool IsPaused => _paused;

    /// <summary>
    /// True when this session uses window-local capture (CreateForWindow/PrintWindow) and keeps
    /// the snip overlay visible. UI must keep the frozen selection preview (no Opacity=0 hole)
    /// so the selection does not go blank while the overlay stays on top.
    /// </summary>
    public bool PreferWindowCapture => _preferWindowCapture;

    public ScrollCaptureController(
        ICaptureService capture,
        Panel overlayHost,
        Int32Rect captureRect,
        IntPtr overlayHwnd = default,
        int scrollIntervalMs = 200,
        int stepsPerTick = 1,
        bool scrollUp = false,
        int maxTiles = 200,
        long captureBudgetBytes = DefaultCaptureBudgetBytes)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _overlayHost = overlayHost ?? throw new ArgumentNullException(nameof(overlayHost));
        _captureRect = captureRect;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(captureRect.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(captureRect.Height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTiles);
        _overlayHwnd = overlayHwnd;
        _scrollIntervalMs = scrollIntervalMs;
        _stepsPerTick = stepsPerTick;
        _scrollUp = scrollUp;
        _maxTiles = maxTiles;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(captureBudgetBytes);
        _captureBudgetBytes = captureBudgetBytes;
        _overlay = new ScrollHintOverlay();
        _dispatcher = overlayHost.Dispatcher;
        _wheelDriver = new ScrollWheelDriver(_captureRect, _overlayHwnd, _scrollUp, _stepsPerTick);
    }

    /// <summary>
    /// Optional area (overlay-host DIP) to center the scroll hint in, e.g. the monitor that holds
    /// the selection on a multi-monitor overlay. Null = center across the whole host.
    /// </summary>
    public Rect? OverlayArea { get; set; }

    /// <summary>
    /// Begin auto-scroll capture. Caller should prepare dim/adorners first; when
    /// <see cref="PreferWindowCapture"/> is true keep the frozen selection preview
    /// (do not blank Opacity / punch a white hole). Call <see cref="ProbeWindowCapture"/>
    /// beforehand so the UI can branch before <see cref="Begin"/>.
    /// </summary>
    public void Begin()
    {
        if (_active || !_captureLoop.IsCompleted || _lifecycle.CurrentCount == 0)
        {
            return;
        }

        _active = true;
        _paused = false;
        _stoppedPending = false;
        _heightCapReached = false;
        _memoryCapReached = false;
        _discarding = false;
        Interlocked.Exchange(ref _stopNotified, 0);
        Interlocked.Exchange(ref _captureBusy, 0);
        DisposeTiles();

        ShowOverlay();
        PostToOverlay(() => _overlay.ShowManualCapturing(0));
        SnipVerbose.Scroll("[scroll] auto-scroll started");

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        StartStopGuard();
        _captureLoop = AutoScrollLoopAsync(_cts.Token);
    }

    private async Task AutoScrollLoopAsync(CancellationToken ct)
    {
        int consecutiveDups = 0;
        int consecutiveWheelFails = 0;
        int successfulWheels = 0;
        int projectedHeight = 0;
        int maxHeight = int.MaxValue;
        int scrollHint = 0;
        string? autoStopReason = null;

        try
        {
            // Probe may already have run from SnipWindow so the frozen preview was kept
            // for the window-capture path.
            EnsureWindowCaptureProbed();

            // Always SW_HIDE the overlay for the whole scroll session, even on the
            // window-capture path: Chromium/Edge ignore the injected wheel while the
            // topmost overlay covers the selection. #101 kept the overlay visible
            // (ClearScrollCaptureHole) and the wheel stopped reaching Chrome — every
            // PrintWindow tile came back identical and the loop auto-stopped after 4
            // duplicates. Hiding the overlay lets SendInput hit-test Chrome directly
            // (the #89/#90 mechanism); PrintWindow tiles are unaffected by overlay
            // visibility. The stop strip is a separate window and stays visible.
            BeginSessionOverlayHide();
            Log.Info(
                _preferWindowCapture
                    ? $"Snip scroll: session SW_HIDE for Edge wheel (window-capture tiles via PrintWindow hwnd=0x{_windowCaptureHwnd.ToInt64():X})"
                    : "Snip scroll: overlay session SW_HIDE for Edge wheel/capture (window-capture unavailable)",
                typeof(ScrollCaptureController));

            var first = await CaptureOnceSafeAsync().ConfigureAwait(false);
            if (first != null && _active && !ct.IsCancellationRequested)
            {
                if (!TryRetainTile(first))
                {
                    first.Dispose();
                    autoStopReason = "raw capture memory budget";
                    return;
                }

                projectedHeight = first.Height;
                maxHeight = ScrollStitcher.ResolveMaxStitchedHeight(first.Width);
                _stopGuard?.SetTileCount(_tiles.Count);
                NotifyLatestTileCaptured(first);
            }
            else if (first == null)
            {
                Log.Warn("Snip scroll: first tile capture failed", typeof(ScrollCaptureController));
            }
            else
            {
                first.Dispose();
                return;
            }

            if (ct.IsCancellationRequested || !_active || _tiles.Count >= _maxTiles)
            {
                return;
            }

            // Focus underlay + hold cursor while overlay is hidden so the click hits Edge.
            BeginPointerHoldAtCenter();
            MaybeWarnElevatedTarget();

            // Mouse guard arms once the cursor has been inside the selection, so starting
            // from the toolbar (outside the selection) does not pause immediately.
            bool guardArmed = false;
            while (!ct.IsCancellationRequested && _active && _tiles.Count < _maxTiles)
            {
                if (_stopGuard != null && _stopGuard.PollStopKeys())
                {
                    break;
                }

                // Programmatic hold keeps the cursor at selection center; do not false-pause.
                bool inside = Win32CaptureService.IsScrollPointerHeld || IsCursorInsideCapture();
                guardArmed |= inside;
                if (guardArmed && !inside)
                {
                    if (!_paused)
                    {
                        _paused = true;
                        PostToOverlay(() => _overlay.ShowPaused());
                        _stopGuard?.SetPaused(true);
                        SnipVerbose.Scroll("[scroll] paused — cursor left selection");
                    }

                    if (!await DelayCancelableAsync(_scrollIntervalMs, ct).ConfigureAwait(false))
                    {
                        break;
                    }

                    continue;
                }

                if (_paused)
                {
                    _paused = false;
                    _stopGuard?.SetPaused(false);
                    SnipVerbose.Scroll("[scroll] resumed — cursor back in selection");
                }

                PostToOverlay(() => _overlay.ShowCapturing(_tiles.Count + 1));

                // A single injected-wheel failure must not kill the whole session:
                // an unhandled exception here used to abort the loop body and leave
                // _active true with the hint stuck on the next tile.
                bool wheeled;
                try
                {
                    wheeled = SimulateWheelAtCenter();
                }
                catch (Exception ex)
                {
                    Log.Exception($"Snip scroll wheel injection failed: {ex.Message}", ex, typeof(ScrollCaptureController));
                    wheeled = false;
                }

                if (wheeled)
                {
                    consecutiveWheelFails = 0;
                    successfulWheels++;
                }
                else
                {
                    consecutiveWheelFails++;
                    if (consecutiveWheelFails >= ConsecutiveWheelFailStopThreshold)
                    {
                        autoStopReason = $"wheel target unresolved after {consecutiveWheelFails} failures";
                        Log.Warn(
                            $"Snip scroll auto-stop: {autoStopReason} ({_tiles.Count} tile(s))",
                            typeof(ScrollCaptureController));
                        break;
                    }
                }

                int settleMs = _scrollIntervalMs;
                if (successfulWheels > 0 && successfulWheels <= MinSuccessfulWheelsBeforeDuplicateStop)
                {
                    settleMs += EarlyTileExtraSettleMs;
                }
                else if (consecutiveDups == 0 && successfulWheels > MinSuccessfulWheelsBeforeDuplicateStop)
                {
                    // Scroll rhythm is stable and pages keep advancing: trim the base
                    // interval instead of paying the full conservative settle per tick.
                    settleMs = Math.Max(MinStableScrollIntervalMs, (settleMs * 3) / 4);
                }

                if (!await DelayCancelableAsync(settleMs, ct).ConfigureAwait(false))
                {
                    break;
                }

                // Capture while overlay stays session-hidden so BitBlt reads live Edge.
                ScrollTilePixels? bmp = await CaptureOnceSafeAsync().ConfigureAwait(false);

                if (bmp == null || ct.IsCancellationRequested || !_active)
                {
                    bmp?.Dispose();
                    break;
                }

                using var pendingTile = new PendingScrollTile(bmp);
                bool duplicate = false;
                if (_tiles.Count > 0)
                {
                    duplicate = ScrollStitcher.IsNearlyIdentical(_tiles[_tiles.Count - 1], bmp);
                }

                if (duplicate)
                {
                    // Failed wheels produce identical tiles; never count those toward end-of-page stop.
                    if (!ShouldCountDuplicateTowardAutoStop(wheeled, successfulWheels))
                    {
                        consecutiveDups = 0;
                        SnipVerbose.Scroll("[scroll] duplicate after failed wheel — streak not counted");
                        continue;
                    }

                    consecutiveDups++;
                    SnipVerbose.Scroll($"[scroll] duplicate tile (streak={consecutiveDups}) — not kept");
                    if (consecutiveDups >= ConsecutiveDuplicateStopThreshold)
                    {
                        autoStopReason =
                            $"page no longer scrolling (dup streak={consecutiveDups}/{ConsecutiveDuplicateStopThreshold}, wheels={successfulWheels})";
                        Log.Warn(
                            $"Snip scroll auto-stop: {autoStopReason} ({_tiles.Count} tile(s))",
                            typeof(ScrollCaptureController));
                        SnipVerbose.Scroll($"[scroll] auto-stop — {autoStopReason}");
                        break;
                    }

                    continue;
                }

                consecutiveDups = 0;

                if (!CanRetainTile(bmp))
                {
                    _memoryCapReached = true;
                    autoStopReason = "raw capture memory budget";
                    break;
                }

                // Scroll-up: newest tile sits on top, so measure older-below-newer (same row count).
                int contributed;
                if (_tiles.Count == 0)
                {
                    contributed = bmp.Height;
                }
                else
                {
                    var alignment = _scrollUp
                        ? ScrollStitcher.AlignTiles(bmp, _tiles[_tiles.Count - 1], scrollHint)
                        : ScrollStitcher.AlignTiles(_tiles[_tiles.Count - 1], bmp, scrollHint);
                    _alignments.Add(alignment);
                    contributed = alignment.ContributedRows(bmp.Height);
                }

                if (contributed > 0 && contributed < bmp.Height)
                {
                    scrollHint = contributed;
                }

                _tiles.Add(bmp);
                _retainedBytes += bmp.DangerousGetArray().LongLength;
                pendingTile.TransferOwnership();
                projectedHeight += contributed;
                NotifyLatestTileCaptured(bmp);
                PostToOverlay(() => _overlay.ShowManualCapturing(_tiles.Count));
                _stopGuard?.SetTileCount(_tiles.Count);
                SnipVerbose.Scroll($"[scroll] tile #{_tiles.Count} captured (projected h={projectedHeight}/{maxHeight})");

                if (projectedHeight >= maxHeight)
                {
                    _heightCapReached = true;
                    _maxHeightPx = maxHeight;
                    autoStopReason = $"stitched height cap ({maxHeight}px)";
                    Log.Warn(
                        $"Snip scroll auto-stop: {autoStopReason} ({_tiles.Count} tile(s))",
                        typeof(ScrollCaptureController));
                    SnipVerbose.Scroll("[scroll] auto-stop — stitched height cap reached");
                    break;
                }
            }

            if (autoStopReason == null && !ct.IsCancellationRequested && _tiles.Count >= _maxTiles)
            {
                autoStopReason = $"max tiles ({_maxTiles})";
                Log.Warn(
                    $"Snip scroll auto-stop: {autoStopReason} ({_tiles.Count} tile(s))",
                    typeof(ScrollCaptureController));
            }
        }
        catch (Exception ex)
        {
            // Fire-and-forget task: an exception escaping here would leave _active=true
            // (IsActive stuck) and the UI hint frozen on the next tile. Log it, end the
            // session, and keep the captured tiles so the user can still stitch them.
            autoStopReason = $"loop exception: {ex.Message}";
            Log.Exception($"Snip scroll loop crashed: {ex.Message}", ex, typeof(ScrollCaptureController));
        }
        finally
        {
            _active = false;

            // Strip first, then unhide overlay — avoids z-order race (strip over restored
            // snip / toolbar flash) when mid-stop and loop exit interleave.
            await _dispatcher.InvokeAsync(RestoreAfterScrollSession);

            Log.Info(
                $"Snip scroll loop exit: {_tiles.Count} tile(s), reason={autoStopReason ?? "stop signal"}",
                typeof(ScrollCaptureController));
            if (!_discarding)
            {
                await FinishCapturingUiAsync(autoStopped: !ct.IsCancellationRequested).ConfigureAwait(false);
            }
        }
    }

    private bool CanRetainTile(ScrollTilePixels tile)
        => tile.DangerousGetArray().LongLength <= _captureBudgetBytes - _retainedBytes;

    private bool TryRetainTile(ScrollTilePixels tile)
    {
        if (!CanRetainTile(tile))
        {
            _memoryCapReached = true;
            return false;
        }

        _tiles.Add(tile);
        _retainedBytes += tile.DangerousGetArray().LongLength;
        return true;
    }

    private sealed class PendingScrollTile : IDisposable
    {
        private ScrollTilePixels? _tile;

        public PendingScrollTile(ScrollTilePixels tile) => _tile = tile;

        public void TransferOwnership() => _tile = null;

        public void Dispose() => _tile?.Dispose();
    }

    /// <summary>
    /// Duplicate tiles only count toward end-of-page auto-stop after enough successful
    /// wheels (Chromium often needs a few ticks before pixels move) and when the latest
    /// wheel also succeeded.
    /// </summary>
    internal static bool ShouldCountDuplicateTowardAutoStop(bool lastWheelSucceeded, int successfulWheelCount)
        => lastWheelSucceeded && successfulWheelCount >= MinSuccessfulWheelsBeforeDuplicateStop;

    private void StartStopGuard()
    {
        DisposeStopGuard();
        if (_overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            double dpi = 1.0;
            try
            {
                dpi = _dispatcher.Invoke(() =>
                {
                    var src = PresentationSource.FromVisual(_overlayHost);
                    return src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                });
            }
            catch (Exception)
            {
                dpi = 1.0;
            }

            _stopGuard = new ScrollCaptureStopGuard(
                onStop: RequestManualStopFromGuard,
                capturePhysicalPx: _captureRect,
                dpiScale: dpi,
                dispatcher: _dispatcher);
            _stopGuard.Start();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip scroll stop guard start failed: {ex.Message}", ex, typeof(ScrollCaptureController));
            _stopGuard = null;
        }
    }

    private void RequestManualStopFromGuard()
    {
        try
        {
            _cts?.Cancel();
            _active = false;
            SnipVerbose.Scroll("[scroll] stop guard cancelled CTS (keep tiles)");
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip scroll stop guard cancel failed: {ex.Message}", typeof(ScrollCaptureController));
        }
    }

    private void DisposeStopGuard()
    {
        var g = _stopGuard;
        _stopGuard = null;
        try
        {
            g?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip scroll stop guard dispose failed: {ex.Message}", typeof(ScrollCaptureController));
        }
    }

    /// <summary>
    /// Ordered teardown after scroll: close stop strip → restore snip HWND → release pointer hold.
    /// Call from loop finally, Stop, and Cancel so mid-stop and auto-stop share one path.
    /// </summary>
    private void RestoreAfterScrollSession()
    {
        DisposeStopGuard();
        EndSessionOverlayHide();
        if (_pointerHoldStarted)
        {
            _pointerHoldStarted = false;
            EndPointerHold();
        }
    }

    private void BeginSessionOverlayHide()
    {
        if (_overlayHwnd == IntPtr.Zero || _sessionOverlayHidden)
        {
            return;
        }

        Win32CaptureService.BeginScrollSessionOverlayHide(_overlayHwnd);
        _sessionOverlayHidden = true;
    }

    private void EndSessionOverlayHide()
    {
        if (!_sessionOverlayHidden)
        {
            return;
        }

        _sessionOverlayHidden = false;
        try
        {
            Win32CaptureService.EndScrollSessionOverlayHide(_overlayHwnd);
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip scroll EndScrollSessionOverlayHide failed: {ex.Message}", typeof(ScrollCaptureController));
        }
    }

    /// <summary>
    /// Delay in short slices so Esc/Space mid-stop is responsive during settle.
    /// Returns false when cancelled or stop key fired.
    /// </summary>
    private async Task<bool> DelayCancelableAsync(int totalMs, CancellationToken ct)
    {
        int remaining = Math.Max(0, totalMs);
        while (remaining > 0)
        {
            if (ct.IsCancellationRequested || !_active)
            {
                return false;
            }

            if (_stopGuard != null && _stopGuard.PollStopKeys())
            {
                return false;
            }

            int slice = Math.Min(40, remaining);
            try
            {
                await Task.Delay(slice, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return false;
            }

            remaining -= slice;
        }

        return !ct.IsCancellationRequested && _active;
    }

    private bool IsCursorInsideCapture()
    {
        if (!Win32.GetCursorPos(out var pt))
        {
            return true;
        }

        return IsPointInside(_captureRect, pt.X, pt.Y);
    }

    /// <summary>Half-open hit test in physical pixels (right/bottom edge excluded).</summary>
    internal static bool IsPointInside(Int32Rect rect, int x, int y)
        => rect.Width > 0 && rect.Height > 0
            && x >= rect.X && x < rect.X + rect.Width
            && y >= rect.Y && y < rect.Y + rect.Height;

    /// <summary>
    /// Scroll-up sessions capture newest content on top; reverse so the stitcher
    /// always sees a top-to-bottom sequence.
    /// </summary>
    internal static T[] OrderTilesForStitch<T>(IReadOnlyList<T> tiles, bool scrollUp)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        var arr = new T[tiles.Count];
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i] = tiles[scrollUp ? arr.Length - 1 - i : i];
        }

        return arr;
    }

    private bool SimulateWheelAtCenter() => _wheelDriver.SendWheel();

    /// <summary>
    /// Tip when the underlay HWND is higher integrity than this process (UIPI blocks SendInput).
    /// Overlay is usually session-hidden; the stop strip carries the lasting tip.
    /// </summary>
    private void MaybeWarnElevatedTarget()
    {
        try
        {
            var (cx, cy) = _wheelDriver.Center;
            var pt = new Win32.POINT { X = cx, Y = cy };
            IntPtr target = Win32CaptureService.ResolveScrollTargetAt(pt, _overlayHwnd);
            if (target == IntPtr.Zero || !ProcessIntegrity.IsHigherThanCurrent(target))
            {
                return;
            }

            PostToOverlay(() => _overlay.ShowUipiWarning());
            _stopGuard?.SetUipiWarning(true);
            SnipVerbose.Scroll("[scroll] UIPI: underlay higher integrity than host - tip shown");
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip scroll UIPI check failed: {ex.Message}", typeof(ScrollCaptureController));
        }
    }

    private void BeginPointerHoldAtCenter()
    {
        _pointerHoldStarted = true;
        _wheelDriver.BeginPointerHold();
    }

    private static void EndPointerHold() => ScrollWheelDriver.ReleasePointer();
}
