// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Core;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// The last confirmed capture selection, in virtual-desktop physical pixels,
/// plus the monitor it was taken on (device name, physical bounds, DPI scale
/// at capture time). Physical pixels are DPI-independent: a pure DPI change
/// keeps the same rect, while a resolution/layout change is resolved
/// proportionally by <see cref="LastSelectionResolver"/>.
/// </summary>
internal sealed record LastSelection(
    Int32Rect PhysicalRect,
    string MonitorDeviceName,
    Int32Rect MonitorBounds,
    double DpiScale);

/// <summary>How a stored selection mapped onto the current display layout.</summary>
internal enum LastSelectionResolution
{
    /// <summary>Same monitor, same bounds: the rect is reused verbatim.</summary>
    Exact,

    /// <summary>Same monitor, changed bounds: scaled proportionally to the new bounds.</summary>
    ScaledToMonitor,

    /// <summary>
    /// Monitor gone or rect partly off-desktop: clamped/translated into the
    /// current desktop (size preserved when it fits, shrunk when it does not).
    /// </summary>
    ClampedToDesktop,

    /// <summary>Nothing usable (no stored selection, no monitors, or too small).</summary>
    Unavailable,
}

/// <summary>
/// Encodes/decodes <see cref="LastSelection"/> for the hidden
/// <c>LastSelection</c> settings option and resolves it against the current
/// monitors with safe degradation. Pure logic; no Win32 calls.
/// </summary>
internal static class LastSelectionResolver
{
    /// <summary>Selections smaller than this on either side are not repeatable.</summary>
    public const int MinSize = 5;

    private const string Version = "v1";

    /// <summary>Serializes as <c>v1|x|y|w|h|mx|my|mw|mh|dpi|device</c> (device last, may contain backslashes).</summary>
    public static string Encode(LastSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var r = selection.PhysicalRect;
        var m = selection.MonitorBounds;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Version}|{r.X}|{r.Y}|{r.Width}|{r.Height}|{m.X}|{m.Y}|{m.Width}|{m.Height}|{selection.DpiScale:R}|{selection.MonitorDeviceName}");
    }

    /// <summary>Parses <see cref="Encode"/> output; false for empty/legacy/corrupt values.</summary>
    public static bool TryDecode(string? text, out LastSelection? selection)
    {
        selection = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // Device name is the last field and never contains '|', but split with
        // a cap anyway so an unexpected '|' cannot shift the numeric fields.
        string[] parts = text.Trim().Split('|', 11);
        if (parts.Length != 11 || parts[0] != Version)
        {
            return false;
        }

        if (!TryInt(parts[1], out int x) || !TryInt(parts[2], out int y)
            || !TryInt(parts[3], out int w) || !TryInt(parts[4], out int h)
            || !TryInt(parts[5], out int mx) || !TryInt(parts[6], out int my)
            || !TryInt(parts[7], out int mw) || !TryInt(parts[8], out int mh)
            || !double.TryParse(parts[9], NumberStyles.Float, CultureInfo.InvariantCulture, out double dpi))
        {
            return false;
        }

        if (w < MinSize || h < MinSize || mw <= 0 || mh <= 0 || dpi <= 0.1 || dpi > 8)
        {
            return false;
        }

        selection = new LastSelection(
            new Int32Rect(x, y, w, h),
            parts[10],
            new Int32Rect(mx, my, mw, mh),
            dpi);
        return true;
    }

    /// <summary>
    /// Maps <paramref name="last"/> onto the current physical
    /// <paramref name="monitors"/> (without the synthetic virtual-desktop
    /// entry). Returns the physical rect to pre-select, or null when
    /// <paramref name="resolution"/> is
    /// <see cref="LastSelectionResolution.Unavailable"/> (caller falls back to
    /// a plain region capture).
    /// </summary>
    public static Int32Rect? Resolve(
        LastSelection? last,
        IReadOnlyList<ScreenInfo> monitors,
        out LastSelectionResolution resolution)
    {
        resolution = LastSelectionResolution.Unavailable;
        if (last == null || monitors == null || monitors.Count == 0
            || last.PhysicalRect.Width < MinSize || last.PhysicalRect.Height < MinSize)
        {
            return null;
        }

        ScreenInfo? same = null;
        foreach (var monitor in monitors)
        {
            if (!string.IsNullOrEmpty(last.MonitorDeviceName)
                && string.Equals(monitor.DeviceName, last.MonitorDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                same = monitor;
                break;
            }
        }

        Rect desktop = Union(monitors);
        if (same != null)
        {
            var current = ToInt32Rect(same.Bounds);
            if (current == last.MonitorBounds)
            {
                // Covers pure DPI changes too: physical pixels do not move.
                // A selection spanning onto a since-removed neighbour is
                // intersected with what is still on the desktop.
                var exact = Intersect(last.PhysicalRect, ToInt32Rect(desktop));
                if (IsUsable(exact))
                {
                    resolution = exact == last.PhysicalRect
                        ? LastSelectionResolution.Exact
                        : LastSelectionResolution.ClampedToDesktop;
                    return exact;
                }
            }
            else if (Contains(last.MonitorBounds, last.PhysicalRect))
            {
                // Resolution/layout change on the same monitor: keep the
                // relative position and size within that monitor.
                var scaled = ScaleBetween(last.PhysicalRect, last.MonitorBounds, current);
                scaled = Intersect(scaled, current);
                if (IsUsable(scaled))
                {
                    resolution = LastSelectionResolution.ScaledToMonitor;
                    return scaled;
                }
            }
            else
            {
                // Spanning selection whose anchor monitor moved/resized:
                // absolute pixels are the least surprising mapping left.
                var kept = Intersect(last.PhysicalRect, ToInt32Rect(desktop));
                if (IsUsable(kept))
                {
                    resolution = kept == last.PhysicalRect
                        ? LastSelectionResolution.Exact
                        : LastSelectionResolution.ClampedToDesktop;
                    return kept;
                }
            }
        }

        // Monitor gone (or nothing survived above): translate into the
        // primary/first monitor, preserving size when it fits.
        ScreenInfo target = PrimaryOrFirst(monitors);
        var targetRect = ToInt32Rect(target.Bounds);
        var clamped = ClampInto(last.PhysicalRect, targetRect);
        if (!IsUsable(clamped))
        {
            return null;
        }

        resolution = LastSelectionResolution.ClampedToDesktop;
        return clamped;
    }

    private static bool TryInt(string text, out int value)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool IsUsable(Int32Rect rect) => rect.Width >= MinSize && rect.Height >= MinSize;

    private static bool Contains(Int32Rect outer, Int32Rect inner)
        => inner.X >= outer.X && inner.Y >= outer.Y
            && inner.X + inner.Width <= outer.X + outer.Width
            && inner.Y + inner.Height <= outer.Y + outer.Height;

    private static Int32Rect ToInt32Rect(Rect rect)
        => new Int32Rect(
            (int)Math.Round(rect.X),
            (int)Math.Round(rect.Y),
            (int)Math.Round(rect.Width),
            (int)Math.Round(rect.Height));

    private static Rect Union(IReadOnlyList<ScreenInfo> monitors)
    {
        Rect union = monitors[0].Bounds;
        for (int i = 1; i < monitors.Count; i++)
        {
            union.Union(monitors[i].Bounds);
        }

        return union;
    }

    private static ScreenInfo PrimaryOrFirst(IReadOnlyList<ScreenInfo> monitors)
    {
        foreach (var monitor in monitors)
        {
            if (monitor.IsPrimary)
            {
                return monitor;
            }
        }

        return monitors[0];
    }

    private static Int32Rect Intersect(Int32Rect a, Int32Rect b)
    {
        int x = Math.Max(a.X, b.X);
        int y = Math.Max(a.Y, b.Y);
        int right = Math.Min(a.X + a.Width, b.X + b.Width);
        int bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return new Int32Rect(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }

    private static Int32Rect ScaleBetween(Int32Rect rect, Int32Rect from, Int32Rect to)
    {
        double scaleX = (double)to.Width / from.Width;
        double scaleY = (double)to.Height / from.Height;
        return new Int32Rect(
            to.X + (int)Math.Round((rect.X - from.X) * scaleX),
            to.Y + (int)Math.Round((rect.Y - from.Y) * scaleY),
            Math.Max(1, (int)Math.Round(rect.Width * scaleX)),
            Math.Max(1, (int)Math.Round(rect.Height * scaleY)));
    }

    /// <summary>Shrinks to fit <paramref name="target"/> if needed, then shifts inside it.</summary>
    private static Int32Rect ClampInto(Int32Rect rect, Int32Rect target)
    {
        int width = Math.Min(rect.Width, target.Width);
        int height = Math.Min(rect.Height, target.Height);
        int x = Math.Clamp(rect.X, target.X, target.X + target.Width - width);
        int y = Math.Clamp(rect.Y, target.Y, target.Y + target.Height - height);
        return new Int32Rect(x, y, width, height);
    }
}
