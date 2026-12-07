// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Core;

public sealed partial class Win32CaptureService
{
    /// <summary>Settle delay after SetCursorPos / focus click before wheel (Chromium hit-test).</summary>
    internal const int ScrollPointerSettleMs = 80;

    /// <summary>Expected <c>sizeof(INPUT)</c>: 40 on x64, 28 on x86.</summary>
    internal static int ExpectedSendInputStructSize
        => IntPtr.Size == 8 ? 40 : 28;

    private static readonly object ScrollPointerLock = new();
    private static bool _scrollPointerHeld;
    private static Win32.POINT _scrollPointerSaved;
    private static bool _scrollPointerHadSaved;
    private static bool _scrollFocusClickDone;

    /// <summary>True while scroll capture holds the cursor over the selection center.</summary>
    internal static bool IsScrollPointerHeld
    {
        get
        {
            lock (ScrollPointerLock)
            {
                return _scrollPointerHeld;
            }
        }
    }

    /// <summary>
    /// Move the cursor to the selection center and keep it there until
    /// <see cref="EndScrollPointerHold"/>. Optionally injects a left click so
    /// Chromium/Edge take focus before the first wheel. When
    /// <paramref name="skipOverlayHwnd"/> is set, briefly marks the overlay
    /// <c>WS_EX_TRANSPARENT</c> for the click so hit-testing reaches the underlay
    /// even if <c>SetWindowRgn</c> hole hit-test is incomplete.
    /// </summary>
    public static void BeginScrollPointerHold(
        int physicalX,
        int physicalY,
        bool injectFocusClick = true,
        IntPtr skipOverlayHwnd = default)
    {
        lock (ScrollPointerLock)
        {
            if (!_scrollPointerHeld)
            {
                _scrollPointerHadSaved = Win32.GetCursorPos(out _scrollPointerSaved);
                _scrollPointerHeld = true;
                _scrollFocusClickDone = false;
            }
        }

        _ = Win32.SetCursorPos(physicalX, physicalY);
        Thread.Sleep(ScrollPointerSettleMs);

        var pt = new Win32.POINT { X = physicalX, Y = physicalY };
        IntPtr target = ResolveScrollTargetAt(pt, skipOverlayHwnd);
        _ = TryActivateScrollTarget(target);

        if (injectFocusClick)
        {
            bool clicked;
            lock (ScrollPointerLock)
            {
                clicked = !_scrollFocusClickDone;
                if (clicked)
                {
                    _scrollFocusClickDone = true;
                }
            }

            if (clicked)
            {
                bool overlayCovers = IsOverlayCoveringPoint(pt, skipOverlayHwnd);
                using (TemporaryOverlayTransparent(skipOverlayHwnd, force: overlayCovers || skipOverlayHwnd != IntPtr.Zero))
                {
                    _ = Win32.SetCursorPos(physicalX, physicalY);
                    Thread.Sleep(ScrollPointerSettleMs / 2);
                    if (TrySendInputFocusClick())
                    {
                        Log.Info(
                            $"Snip scroll focus click via SendInput at ({physicalX},{physicalY}) overlayCovers={overlayCovers} target={DescribeHwndClass(target)}",
                            typeof(Win32CaptureService));
                        Thread.Sleep(ScrollPointerSettleMs);
                        _ = TryActivateScrollTarget(target);
                    }
                }
            }
        }
    }

    /// <summary>Restore the cursor saved by <see cref="BeginScrollPointerHold"/> (no-op if not held).</summary>
    public static void EndScrollPointerHold()
    {
        Win32.POINT saved = default;
        bool restore = false;
        lock (ScrollPointerLock)
        {
            if (!_scrollPointerHeld)
            {
                return;
            }

            restore = _scrollPointerHadSaved;
            saved = _scrollPointerSaved;
            _scrollPointerHeld = false;
            _scrollPointerHadSaved = false;
            _scrollFocusClickDone = false;
        }

        if (restore)
        {
            _ = Win32.SetCursorPos(saved.X, saved.Y);
        }
    }

    /// <summary>
    /// Deliver a mouse wheel tick at a screen point under the selection hole.
    /// Prefers <c>SendInput(MOUSEEVENTF_WHEEL)</c> while the overlay is briefly
    /// <c>WS_EX_TRANSPARENT</c> so the OS hit-tests Edge/Chromium (hole alone is
    /// often insufficient for Topmost WPF). Activates the underlay, then
    /// <c>PostMessage(WM_MOUSEWHEEL)</c> as a secondary nudge. Falls back to
    /// SendMessage when SendInput fails.
    /// </summary>
    public static bool TrySendWheelAt(
        int physicalX,
        int physicalY,
        int delta,
        IntPtr skipOverlayHwnd = default)
    {
        if (delta == 0)
        {
            return false;
        }

        var pt = new Win32.POINT { X = physicalX, Y = physicalY };
        IntPtr target = ResolveScrollTargetAt(pt, skipOverlayHwnd);
        string targetClass = DescribeHwndClass(target);
        uint targetPid = 0;
        if (target != IntPtr.Zero)
        {
            _ = Win32.GetWindowThreadProcessId(target, out targetPid);
        }

        bool holding;
        lock (ScrollPointerLock)
        {
            holding = _scrollPointerHeld;
        }

        bool moved = false;
        Win32.POINT saved = default;
        if (!holding)
        {
            if (Win32.GetCursorPos(out saved)
                && (saved.X != physicalX || saved.Y != physicalY)
                && Win32.SetCursorPos(physicalX, physicalY))
            {
                moved = true;
            }
            else if (saved.X != physicalX || saved.Y != physicalY)
            {
                _ = Win32.SetCursorPos(physicalX, physicalY);
            }
        }
        else
        {
            _ = Win32.SetCursorPos(physicalX, physicalY);
        }

        // Chromium often ignores a wheel that arrives before hit-testing settles.
        // Pointer already held at center → the cursor never moved; a short settle
        // suffices and the per-tick cadence stays out of hard Sleep territory.
        Thread.Sleep(holding ? ScrollPointerSettleMs / 4 : ScrollPointerSettleMs);

        bool overlayCovers = IsOverlayCoveringPoint(pt, skipOverlayHwnd);
        _ = TryActivateScrollTarget(target);

        try
        {
            using (TemporaryOverlayTransparent(skipOverlayHwnd, force: skipOverlayHwnd != IntPtr.Zero))
            {
                _ = Win32.SetCursorPos(physicalX, physicalY);
                if (!holding)
                {
                    Thread.Sleep(ScrollPointerSettleMs / 4);
                }

                if (TrySendInputWheel(delta))
                {
                    // Real input first; PostMessage nudges render host + parent + root
                    // (Chromium sometimes only handles wheel on Intermediate/WidgetWin).
                    PostWheelNudge(target, physicalX, physicalY, delta);

                    bool overlayHidden = skipOverlayHwnd != IntPtr.Zero
                        && !Win32.IsWindowVisible(skipOverlayHwnd);
                    Log.Info(
                        $"Snip scroll wheel via SendInput at ({physicalX},{physicalY}) delta={delta} target={targetClass} pid={targetPid} overlayCovers={overlayCovers} overlayHidden={overlayHidden}",
                        typeof(Win32CaptureService));
                    return true;
                }
            }

            int sendInputErr = Marshal.GetLastWin32Error();

            // UIA ScrollPattern before synthetic WM_MOUSEWHEEL — works when the host
            // ignores injected messages but exposes a scrollable automation peer.
            if (UiaScrollFallback.TryScrollAt(physicalX, physicalY, delta))
            {
                Log.Info(
                    $"Snip scroll wheel via UIA after SendInput fail (err={sendInputErr}) at ({physicalX},{physicalY}) delta={delta} target={targetClass}",
                    typeof(Win32CaptureService));
                return true;
            }

            if (target == IntPtr.Zero)
            {
                Log.Warn(
                    $"Snip scroll SendInput failed (err={sendInputErr}) and no underlay HWND at ({physicalX},{physicalY}) overlayCovers={overlayCovers}",
                    typeof(Win32CaptureService));
                return false;
            }

            IntPtr wParamFb = PackWheelWParam(delta);
            IntPtr lParamFb = PackWheelLParam(physicalX, physicalY);
            _ = Win32.SendMessage(target, Win32.WmMouseWheel, wParamFb, lParamFb);
            Log.Warn(
                $"Snip scroll wheel fallback SendMessage at ({physicalX},{physicalY}) delta={delta} target={targetClass} pid={targetPid} overlayCovers={overlayCovers} (SendInput err={sendInputErr})",
                typeof(Win32CaptureService));
            return true;
        }
        finally
        {
            if (moved && !holding)
            {
                _ = Win32.SetCursorPos(saved.X, saved.Y);
            }
        }
    }

    /// <summary>
    /// AttachThreadInput + BringWindowToTop + SetForegroundWindow so Chromium
    /// accepts the following wheel (foreground-lock safe best-effort).
    /// </summary>
    internal static bool TryActivateScrollTarget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        IntPtr root = Win32.GetAncestor(hwnd, Win32.GaRoot);
        if (root == IntPtr.Zero)
        {
            root = hwnd;
        }

        IntPtr foreground = Win32.GetForegroundWindow();
        if (foreground == root)
        {
            return true;
        }

        uint ourTid = Win32.GetCurrentThreadId();
        uint fgTid = 0;
        if (foreground != IntPtr.Zero)
        {
            fgTid = Win32.GetWindowThreadProcessId(foreground, out _);
        }

        uint targetTid = Win32.GetWindowThreadProcessId(root, out _);
        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != ourTid)
            {
                attachedFg = Win32.AttachThreadInput(ourTid, fgTid, true);
            }

            if (targetTid != 0 && targetTid != ourTid)
            {
                attachedTarget = Win32.AttachThreadInput(ourTid, targetTid, true);
            }

            _ = Win32.BringWindowToTop(root);
            bool ok = Win32.SetForegroundWindow(root);
            if (!ok)
            {
                Log.Warn(
                    $"Snip scroll SetForegroundWindow failed for {DescribeHwndClass(root)} (err={Marshal.GetLastWin32Error()})",
                    typeof(Win32CaptureService));
            }

            return ok;
        }
        finally
        {
            if (attachedTarget)
            {
                _ = Win32.AttachThreadInput(ourTid, targetTid, false);
            }

            if (attachedFg)
            {
                _ = Win32.AttachThreadInput(ourTid, fgTid, false);
            }
        }
    }

    /// <summary>True when <see cref="Win32.WindowFromPoint"/> hits the snip overlay at <paramref name="pt"/>.</summary>
    internal static bool IsOverlayCoveringPoint(Win32.POINT pt, IntPtr skipOverlayHwnd)
    {
        if (skipOverlayHwnd == IntPtr.Zero)
        {
            return false;
        }

        IntPtr hit = Win32.WindowFromPoint(pt);
        return IsOwnedByOverlay(hit, skipOverlayHwnd);
    }

    /// <summary>
    /// Fully hide the snip overlay HWND for a wheel+capture cycle so Edge/Chromium
    /// is the real topmost surface under the cursor. #88 logs showed
    /// <c>overlayCovers=False</c> with 8× SendInput yet still 1 tile — hole /
    /// WS_EX_TRANSPARENT hit-test was not the blocking factor; a Topmost WPF
    /// window can still prevent Chromium from accepting scroll input.
    /// Restores with <c>SW_SHOWNOACTIVATE</c> so Edge keeps focus.
    /// Prefer <see cref="BeginScrollSessionOverlayHide"/> for the whole scroll
    /// session to avoid per-cycle flicker.
    /// </summary>
    public static IDisposable TemporaryHideOverlayWindow(IntPtr overlayHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || !Win32.IsWindowVisible(overlayHwnd))
        {
            return TemporaryHideScope.None;
        }

        HideOverlayWindowCore(overlayHwnd, flushDwm: true);
        return new TemporaryHideScope(overlayHwnd);
    }

    /// <summary>
    /// Hide the snip overlay once for the entire scroll session (no per-cycle
    /// SW_SHOW). Pair with <see cref="EndScrollSessionOverlayHide"/>.
    /// </summary>
    public static void BeginScrollSessionOverlayHide(IntPtr overlayHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || !Win32.IsWindowVisible(overlayHwnd))
        {
            return;
        }

        HideOverlayWindowCore(overlayHwnd, flushDwm: true);
    }

    /// <summary>Restore the snip overlay after a session-long hide (no activate).</summary>
    public static void EndScrollSessionOverlayHide(IntPtr overlayHwnd)
    {
        if (overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        RestoreOverlayWindowCore(overlayHwnd);
    }

    private static void HideOverlayWindowCore(IntPtr overlayHwnd, bool flushDwm)
    {
        _ = Win32.ShowWindow(overlayHwnd, Win32.SwHide);

        if (!flushDwm)
        {
            return;
        }

        // Let DWM drop the topmost surface before SendInput / BitBlt.
        Thread.Sleep(16);
        try
        {
            _ = Win32.DwmFlush();
        }
        catch (Exception)
        {
            // DwmFlush is best-effort on some sessions.
        }
    }

    private static void RestoreOverlayWindowCore(IntPtr hwnd)
    {
        _ = Win32.ShowWindow(hwnd, Win32.SwShowNoActivate);
        _ = Win32.SetWindowPos(
            hwnd,
            Win32.HwndTopmost,
            0,
            0,
            0,
            0,
            Win32.SwpNoMove | Win32.SwpNoSize | Win32.SwpNoActivate);
    }

    /// <summary>
    /// Post <c>WM_MOUSEWHEEL</c> to the hit target, its parent, and the root
    /// top-level window (screen coords in LPARAM). Chromium may ignore some.
    /// </summary>
    internal static void PostWheelNudge(IntPtr target, int physicalX, int physicalY, int delta)
    {
        if (target == IntPtr.Zero || delta == 0)
        {
            return;
        }

        IntPtr wParam = PackWheelWParam(delta);
        IntPtr lParam = PackWheelLParam(physicalX, physicalY);
        _ = Win32.PostMessage(target, Win32.WmMouseWheel, wParam, lParam);

        IntPtr parent = Win32.GetAncestor(target, Win32.GaParent);
        if (parent != IntPtr.Zero && parent != target)
        {
            _ = Win32.PostMessage(parent, Win32.WmMouseWheel, wParam, lParam);
        }

        IntPtr root = Win32.GetAncestor(target, Win32.GaRoot);
        if (root != IntPtr.Zero && root != target && root != parent)
        {
            _ = Win32.PostMessage(root, Win32.WmMouseWheel, wParam, lParam);
        }
    }

    private readonly struct TemporaryHideScope : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly bool _active;

        public static TemporaryHideScope None => default;

        public TemporaryHideScope(IntPtr hwnd)
        {
            _hwnd = hwnd;
            _active = hwnd != IntPtr.Zero;
        }

        public void Dispose()
        {
            if (!_active)
            {
                return;
            }

            RestoreOverlayWindowCore(_hwnd);
        }
    }

    /// <summary>
    /// Briefly OR <c>WS_EX_TRANSPARENT</c> onto the overlay so SendInput hit-tests
    /// the underlay. No-op when <paramref name="overlayHwnd"/> is zero or <paramref name="force"/> is false.
    /// </summary>
    private static TemporaryStyleScope TemporaryOverlayTransparent(IntPtr overlayHwnd, bool force)
    {
        if (!force || overlayHwnd == IntPtr.Zero)
        {
            return TemporaryStyleScope.None;
        }

        IntPtr prev = Win32.GetWindowLongPtr(overlayHwnd, Win32.GwlExStyle);
#pragma warning disable CA2020 // OR of style bits into IntPtr; same pattern as WM_MOUSEWHEEL packing.
        _ = Win32.SetWindowLongPtr(
            overlayHwnd,
            Win32.GwlExStyle,
            unchecked((IntPtr)(prev.ToInt64() | Win32.WsExTransparent)));
#pragma warning restore CA2020
        return new TemporaryStyleScope(overlayHwnd, prev);
    }

    private readonly struct TemporaryStyleScope : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly IntPtr _prev;
        private readonly bool _active;

        public static TemporaryStyleScope None => default;

        public TemporaryStyleScope(IntPtr hwnd, IntPtr prev)
        {
            _hwnd = hwnd;
            _prev = prev;
            _active = hwnd != IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_active)
            {
                _ = Win32.SetWindowLongPtr(_hwnd, Win32.GwlExStyle, _prev);
            }
        }
    }

    /// <summary>Pack signed wheel delta into <c>WM_MOUSEWHEEL</c> WPARAM (high word).</summary>
    internal static IntPtr PackWheelWParam(int delta)
    {
#pragma warning disable CA2020 // WM_MOUSEWHEEL packs signed delta into WPARAM bits.
        return unchecked((IntPtr)((delta << 16) & 0xFFFFFFFF));
#pragma warning restore CA2020
    }

    /// <summary>Pack screen coords into <c>WM_MOUSEWHEEL</c> LPARAM.</summary>
    internal static IntPtr PackWheelLParam(int physicalX, int physicalY)
    {
#pragma warning disable CA2020 // WM_MOUSEWHEEL packs coords into LPARAM bits.
        return unchecked((IntPtr)((uint)(((physicalY & 0xFFFF) << 16) | (physicalX & 0xFFFF))));
#pragma warning restore CA2020
    }

    /// <summary>Pack signed wheel delta for <c>MOUSEINPUT.mouseData</c> with <c>MOUSEEVENTF_WHEEL</c>.</summary>
    internal static uint PackSendInputWheelData(int delta)
        => unchecked((uint)delta);

    /// <summary>Build a mouse <see cref="Win32.INPUT"/> with the given flags / data.</summary>
    internal static Win32.INPUT CreateMouseInput(uint flags, uint mouseData = 0, int dx = 0, int dy = 0)
        => new()
        {
            Type = Win32.InputMouse,
            U = new Win32.INPUTUNION
            {
                Mi = new Win32.MOUSEINPUT
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    DwFlags = flags,
                    Time = 0,
                    DwExtraInfo = IntPtr.Zero,
                },
            },
        };

    /// <summary>Left click (DOWN+UP) via one <c>SendInput</c> array to focus the underlay.</summary>
    internal static bool TrySendInputFocusClick()
    {
        var inputs = new[]
        {
            CreateMouseInput(Win32.MouseEventFLeftDown),
            CreateMouseInput(Win32.MouseEventFLeftUp),
        };
        uint sent = Win32.SendInput((uint)inputs.Length, inputs, Win32.InputSize);
        return sent == (uint)inputs.Length;
    }

    /// <summary>Inject one wheel tick via <c>SendInput</c>. Returns false when the API reports no events.</summary>
    internal static bool TrySendInputWheel(int delta)
    {
        var inputs = new[]
        {
            CreateMouseInput(Win32.MouseEventFWheel, PackSendInputWheelData(delta)),
        };
        uint sent = Win32.SendInput((uint)inputs.Length, inputs, Win32.InputSize);
        return sent == (uint)inputs.Length;
    }

    private static string DescribeHwndClass(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return "(none)";
        }

        var sb = new StringBuilder(256);
        int n = Win32.GetClassName(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : $"hwnd=0x{hwnd.ToInt64():X}";
    }

    /// <summary>
    /// HWND that should receive <c>WM_MOUSEWHEEL</c> at <paramref name="pt"/>.
    /// When the snip overlay (or a child) is on top, walk Z-order / briefly mark the
    /// overlay <c>WS_EX_TRANSPARENT</c> so the live window under the selection hole is used
    /// instead of returning <see cref="IntPtr.Zero"/> (which made every wheel fail).
    /// </summary>
    internal static IntPtr ResolveScrollTargetAt(Win32.POINT pt, IntPtr skipOverlayHwnd)
    {
        IntPtr hit = Win32.WindowFromPoint(pt);
        if (hit == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (skipOverlayHwnd != IntPtr.Zero && IsOwnedByOverlay(hit, skipOverlayHwnd))
        {
            hit = FindTopLevelBeneathOverlay(pt, skipOverlayHwnd);
            if (hit == IntPtr.Zero)
            {
                hit = WindowFromPointWithOverlayTransparent(pt, skipOverlayHwnd);
            }

            if (hit == IntPtr.Zero || IsOwnedByOverlay(hit, skipOverlayHwnd))
            {
                return IntPtr.Zero;
            }
        }

        IntPtr root = Win32.GetAncestor(hit, Win32.GaRoot);
        if (root == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (skipOverlayHwnd != IntPtr.Zero && IsOwnedByOverlay(root, skipOverlayHwnd))
        {
            return IntPtr.Zero;
        }

        return FindDeepestChildAt(root, pt);
    }

    /// <summary>True when <paramref name="hwnd"/> is the overlay or lives under its root.</summary>
    internal static bool IsOwnedByOverlay(IntPtr hwnd, IntPtr overlayHwnd)
    {
        if (hwnd == IntPtr.Zero || overlayHwnd == IntPtr.Zero)
        {
            return false;
        }

        if (hwnd == overlayHwnd)
        {
            return true;
        }

        IntPtr root = Win32.GetAncestor(hwnd, Win32.GaRoot);
        return root == overlayHwnd;
    }

    /// <summary>
    /// Next visible top-level window below <paramref name="overlayHwnd"/> whose rect contains <paramref name="pt"/>.
    /// </summary>
    internal static IntPtr FindTopLevelBeneathOverlay(Win32.POINT pt, IntPtr overlayHwnd)
    {
        for (IntPtr w = Win32.GetWindow(overlayHwnd, Win32.GwHwndNext);
             w != IntPtr.Zero;
             w = Win32.GetWindow(w, Win32.GwHwndNext))
        {
            if (!Win32.IsWindowVisible(w) || Win32.IsIconic(w))
            {
                continue;
            }

            if (!Win32.GetWindowRect(w, out Win32.RECT rc))
            {
                continue;
            }

            if (pt.X < rc.Left || pt.X >= rc.Right || pt.Y < rc.Top || pt.Y >= rc.Bottom)
            {
                continue;
            }

            return w;
        }

        return IntPtr.Zero;
    }

    private static IntPtr WindowFromPointWithOverlayTransparent(Win32.POINT pt, IntPtr overlayHwnd)
    {
        IntPtr prev = Win32.GetWindowLongPtr(overlayHwnd, Win32.GwlExStyle);
#pragma warning disable CA2020 // OR of style bits into IntPtr; same pattern as WM_MOUSEWHEEL packing.
        _ = Win32.SetWindowLongPtr(
            overlayHwnd,
            Win32.GwlExStyle,
            unchecked((IntPtr)(prev.ToInt64() | Win32.WsExTransparent)));
#pragma warning restore CA2020
        try
        {
            return Win32.WindowFromPoint(pt);
        }
        finally
        {
            _ = Win32.SetWindowLongPtr(overlayHwnd, Win32.GwlExStyle, prev);
        }
    }

    private static IntPtr FindDeepestChildAt(IntPtr root, Win32.POINT screenPt)
    {
        IntPtr current = root;
        for (int i = 0; i < 32; i++)
        {
            var clientPt = screenPt;
            _ = Win32.ScreenToClient(current, ref clientPt);
            IntPtr child = Win32.ChildWindowFromPoint(current, clientPt);
            if (child == IntPtr.Zero || child == current)
            {
                break;
            }

            current = child;
        }

        return current;
    }
}
