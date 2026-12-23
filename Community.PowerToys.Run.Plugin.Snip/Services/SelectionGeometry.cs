// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Which selection resize handle is being dragged (mirrors the adorner handles).</summary>
internal enum SelectionResizeHandle
{
    TopLeft,
    Top,
    TopRight,
    Left,
    Right,
    BottomLeft,
    Bottom,
    BottomRight,
}

/// <summary>
/// Pure selection geometry for drag-create and handle-resize, with an optional
/// fixed aspect-ratio lock. All coordinates are overlay DIPs; <c>bounds</c> is
/// the area a locked selection must stay inside (the overlay, or the image
/// rect when editing an existing image). Free mode preserves the historical
/// behavior exactly: no clamping to bounds (the caller clamps image edits).
/// </summary>
internal static class SelectionGeometry
{
    /// <summary>
    /// Width / height for a locked mode; 0 for <see cref="AspectRatioMode.Free"/>.
    /// <see cref="AspectRatioMode.Custom"/> resolves to
    /// <paramref name="customRatio"/> (0 when unset/invalid, i.e. unlocked).
    /// </summary>
    public static double Ratio(AspectRatioMode mode, double customRatio = 0) => mode switch
    {
        AspectRatioMode.SixteenNine => 16.0 / 9.0,
        AspectRatioMode.FourThree => 4.0 / 3.0,
        AspectRatioMode.Square => 1.0,
        AspectRatioMode.Custom => IsValidRatio(customRatio) ? customRatio : 0,
        _ => 0,
    };

    /// <summary>Next mode in the toolbar / R-key cycle: Free → 16:9 → 4:3 → 1:1 → Custom → Free.</summary>
    public static AspectRatioMode Next(AspectRatioMode mode) => mode switch
    {
        AspectRatioMode.Free => AspectRatioMode.SixteenNine,
        AspectRatioMode.SixteenNine => AspectRatioMode.FourThree,
        AspectRatioMode.FourThree => AspectRatioMode.Square,
        AspectRatioMode.Square => AspectRatioMode.Custom,
        _ => AspectRatioMode.Free,
    };

    /// <summary>Usable lock ratio: finite and between 1:10 and 10:1.</summary>
    public static bool IsValidRatio(double ratio)
        => double.IsFinite(ratio) && ratio >= 0.1 && ratio <= 10.0;

    /// <summary>
    /// Parses a user-entered custom ratio ("21:9", "21/9", "2.39:1") into
    /// its value and a normalized "W:H" label. Full-width digits and
    /// separators from a CJK IME ("２１：９", "21／9") are folded to ASCII
    /// first. The label round-trips: reopening the dialog with it and
    /// pressing OK yields the same ratio (the old "0.##" formatting
    /// turned 2.394:1 into 2.39:1 and 0.004:0.004 into the unparseable
    /// "0:0").
    /// </summary>
    public static bool TryParseCustomRatio(string? text, out double ratio, out string label)
    {
        ratio = 0;
        label = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = FoldFullWidth(text.Trim()).Split([':', '/']);
        if (parts.Length != 2
            || !double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double width)
            || !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double height)
            || !double.IsFinite(width)
            || !double.IsFinite(height)
            || width <= 0
            || height <= 0)
        {
            return false;
        }

        ratio = width / height;
        if (!IsValidRatio(ratio))
        {
            ratio = 0;
            return false;
        }

        label = FormatRatioLabel(width, parts[0].Trim(), height, parts[1].Trim(), ratio);
        return true;
    }

    /// <summary>Folds full-width digits/punctuation (CJK IME output) to ASCII.</summary>
    private static string FoldFullWidth(string text)
    {
        char[] chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                >= '０' and <= '９' => (char)('0' + (chars[i] - '０')),
                '：' or '∶' => ':',
                '／' => '/',
                '．' => '.',
                '＋' => '+',
                '－' => '-',
                _ => chars[i],
            };
        }

        return new string(chars);
    }

    private static string FormatRatioLabel(double width, string widthToken, double height, string heightToken, double ratio)
    {
        string label = string.Create(
            CultureInfo.InvariantCulture,
            $"{FormatRatioSide(width, widthToken)}:{FormatRatioSide(height, heightToken)}");
        if (label.Length <= 15)
        {
            return label;
        }

        // Absurd sides ("1000000:476190", "1e308:1e308") would blow up
        // the toolbar chip; fall back to the normalized value form.
        return ratio >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{ratio:0.####}:1")
            : string.Create(CultureInfo.InvariantCulture, $"1:{1.0 / ratio:0.####}");
    }

    private static string FormatRatioSide(double value, string token)
    {
        // Integer sides lose leading zeros / exponent spelling ("021",
        // "1e1" -> "21", "10"); fractional sides keep the user's token
        // verbatim so the label parses back to the exact same value.
        return value == Math.Truncate(value) && value < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : token;
    }

    /// <summary>
    /// Selection for a drag from <paramref name="anchor"/> to
    /// <paramref name="current"/>. Locked modes keep the anchor corner fixed,
    /// fit inside the dragged rectangle (so the pointer stays on or outside
    /// the moving corner), and shrink to stay within <paramref name="bounds"/>.
    /// </summary>
    public static Rect ConstrainDrag(Point anchor, Point current, AspectRatioMode mode, Rect bounds)
        => ConstrainDrag(anchor, current, Ratio(mode), bounds);

    /// <summary>Drag constraint for an explicit ratio value (custom lock); 0 = free.</summary>
    public static Rect ConstrainDrag(Point anchor, Point current, double ratio, Rect bounds)
    {
        if (!double.IsFinite(ratio) || ratio <= 0)
        {
            return Normalize(anchor, current);
        }

        Point start = ClampPoint(anchor, bounds);
        double dx = current.X - start.X;
        double dy = current.Y - start.Y;
        double signX = dx < 0 ? -1 : 1;
        double signY = dy < 0 ? -1 : 1;

        // Largest ratio rect inside the dragged box, then inside bounds.
        double width = Math.Min(Math.Abs(dx), Math.Abs(dy) * ratio);
        double maxWidth = signX > 0 ? bounds.Right - start.X : start.X - bounds.Left;
        double maxHeight = signY > 0 ? bounds.Bottom - start.Y : start.Y - bounds.Top;
        width = Math.Min(width, Math.Min(Math.Max(0, maxWidth), Math.Max(0, maxHeight) * ratio));
        double height = width / ratio;
        return new Rect(
            signX > 0 ? start.X : start.X - width,
            signY > 0 ? start.Y : start.Y - height,
            width,
            height);
    }

    /// <summary>
    /// Selection after dragging <paramref name="handle"/> of
    /// <paramref name="start"/> by (<paramref name="dx"/>, <paramref name="dy"/>).
    /// Locked corner handles anchor the opposite corner (flipping across it is
    /// allowed, like free mode); locked edge handles keep the perpendicular
    /// center fixed and derive the other dimension from the ratio. The result
    /// is shrunk/shifted to stay within <paramref name="bounds"/>.
    /// </summary>
    public static Rect Resize(
        Rect start,
        SelectionResizeHandle handle,
        double dx,
        double dy,
        AspectRatioMode mode,
        Rect bounds)
        => Resize(start, handle, dx, dy, Ratio(mode), bounds);

    /// <summary>Handle resize for an explicit ratio value (custom lock); 0 = free.</summary>
    public static Rect Resize(
        Rect start,
        SelectionResizeHandle handle,
        double dx,
        double dy,
        double ratio,
        Rect bounds)
    {
        if (!double.IsFinite(ratio) || ratio <= 0)
        {
            double l = start.X, t = start.Y, r = start.Right, b = start.Bottom;
            switch (handle)
            {
                case SelectionResizeHandle.TopLeft: l += dx; t += dy; break;
                case SelectionResizeHandle.Top: t += dy; break;
                case SelectionResizeHandle.TopRight: r += dx; t += dy; break;
                case SelectionResizeHandle.Left: l += dx; break;
                case SelectionResizeHandle.Right: r += dx; break;
                case SelectionResizeHandle.BottomLeft: l += dx; b += dy; break;
                case SelectionResizeHandle.Bottom: b += dy; break;
                case SelectionResizeHandle.BottomRight: r += dx; b += dy; break;
            }

            return new Rect(
                Math.Min(l, r),
                Math.Min(t, b),
                Math.Max(1, Math.Abs(r - l)),
                Math.Max(1, Math.Abs(b - t)));
        }

        switch (handle)
        {
            case SelectionResizeHandle.TopLeft:
                return ConstrainDrag(
                    new Point(start.Right, start.Bottom),
                    new Point(start.Left + dx, start.Top + dy),
                    ratio,
                    bounds);
            case SelectionResizeHandle.TopRight:
                return ConstrainDrag(
                    new Point(start.Left, start.Bottom),
                    new Point(start.Right + dx, start.Top + dy),
                    ratio,
                    bounds);
            case SelectionResizeHandle.BottomLeft:
                return ConstrainDrag(
                    new Point(start.Right, start.Top),
                    new Point(start.Left + dx, start.Bottom + dy),
                    ratio,
                    bounds);
            case SelectionResizeHandle.BottomRight:
                return ConstrainDrag(
                    new Point(start.Left, start.Top),
                    new Point(start.Right + dx, start.Bottom + dy),
                    ratio,
                    bounds);
            case SelectionResizeHandle.Left:
            case SelectionResizeHandle.Right:
            {
                double width = handle == SelectionResizeHandle.Right
                    ? Math.Max(1, start.Width + dx)
                    : Math.Max(1, start.Width - dx);
                double height = width / ratio;
                double centerX = handle == SelectionResizeHandle.Right
                    ? start.Left + (width / 2)
                    : start.Right - (width / 2);
                double centerY = start.Top + (start.Height / 2);
                return FitWithin(
                    new Rect(centerX - (width / 2), centerY - (height / 2), width, height),
                    ratio,
                    bounds);
            }

            default: // Top / Bottom
            {
                double height = handle == SelectionResizeHandle.Bottom
                    ? Math.Max(1, start.Height + dy)
                    : Math.Max(1, start.Height - dy);
                double width = height * ratio;
                double centerX = start.Left + (start.Width / 2);
                double centerY = handle == SelectionResizeHandle.Bottom
                    ? start.Top + (height / 2)
                    : start.Bottom - (height / 2);
                return FitWithin(
                    new Rect(centerX - (width / 2), centerY - (height / 2), width, height),
                    ratio,
                    bounds);
            }
        }
    }

    /// <summary>
    /// Shrinks an existing selection to the locked ratio around its center
    /// (used when the user picks a ratio after selecting). Free mode and
    /// degenerate selections are returned unchanged.
    /// </summary>
    public static Rect AdjustExisting(Rect selection, AspectRatioMode mode, Rect bounds)
        => AdjustExisting(selection, Ratio(mode), bounds);

    /// <summary>Center-shrink for an explicit ratio value (custom lock); 0 = unchanged.</summary>
    public static Rect AdjustExisting(Rect selection, double ratio, Rect bounds)
    {
        if (!double.IsFinite(ratio) || ratio <= 0 || selection.Width <= 0 || selection.Height <= 0)
        {
            return selection;
        }

        double width = Math.Min(selection.Width, selection.Height * ratio);
        double height = width / ratio;
        var centered = new Rect(
            selection.Left + ((selection.Width - width) / 2),
            selection.Top + ((selection.Height - height) / 2),
            width,
            height);
        return FitWithin(centered, ratio, bounds);
    }

    /// <summary>
    /// Keyboard nudge of an existing selection by (<paramref name="dx"/>,
    /// <paramref name="dy"/>) DIPs (one axis per key press). Move mode
    /// shifts the rect, clamped inside <paramref name="bounds"/>. Resize
    /// mode anchors the top-left corner and grows/shrinks the bottom-right:
    /// Right/Down grow, Left/Up shrink; with a ratio lock the other
    /// dimension is derived from the changed one, so the ratio is kept.
    /// The size never drops below 5 DIPs (or the current size, for tiny
    /// image-edit selections) and never extends past the bounds.
    /// </summary>
    public static Rect Nudge(Rect selection, double dx, double dy, bool resize, AspectRatioMode mode, Rect bounds)
        => Nudge(selection, dx, dy, resize, Ratio(mode), bounds);

    /// <summary>Keyboard nudge for an explicit ratio value (custom lock); 0 = free.</summary>
    public static Rect Nudge(Rect selection, double dx, double dy, bool resize, double ratio, Rect bounds)
    {
        if (selection.Width <= 0 || selection.Height <= 0
            || !double.IsFinite(dx) || !double.IsFinite(dy))
        {
            return selection;
        }

        if (!double.IsFinite(ratio))
        {
            ratio = 0;
        }

        if (!resize)
        {
            double x = Math.Clamp(
                selection.X + dx,
                bounds.Left,
                Math.Max(bounds.Left, bounds.Right - selection.Width));
            double y = Math.Clamp(
                selection.Y + dy,
                bounds.Top,
                Math.Max(bounds.Top, bounds.Bottom - selection.Height));
            return new Rect(x, y, selection.Width, selection.Height);
        }

        double minWidth = Math.Min(5, selection.Width);
        double minHeight = Math.Min(5, selection.Height);
        double maxWidth = Math.Max(minWidth, bounds.Right - selection.X);
        double maxHeight = Math.Max(minHeight, bounds.Bottom - selection.Y);
        double width = selection.Width;
        double height = selection.Height;

        if (dx != 0)
        {
            width = Math.Clamp(selection.Width + dx, minWidth, maxWidth);
            if (ratio > 0)
            {
                height = width / ratio;
                if (height > maxHeight)
                {
                    height = maxHeight;
                    width = height * ratio;
                }
                else if (height < minHeight)
                {
                    height = minHeight;
                    width = height * ratio;
                }
            }
        }
        else if (dy != 0)
        {
            height = Math.Clamp(selection.Height + dy, minHeight, maxHeight);
            if (ratio > 0)
            {
                width = height * ratio;
                if (width > maxWidth)
                {
                    width = maxWidth;
                    height = width / ratio;
                }
                else if (width < minWidth)
                {
                    width = minWidth;
                    height = width / ratio;
                }
            }
        }

        // The minimum-size floor above can push the derived dimension
        // back past the bounds at extreme ratios (10:1 with only 20 DIP
        // of width left: height floored to 5 forces width 50). Bounds
        // win over the floor; shrink keeping the ratio.
        if (ratio > 0 && (width > maxWidth || height > maxHeight))
        {
            width = Math.Min(maxWidth, maxHeight * ratio);
            height = width / ratio;
        }

        return new Rect(selection.X, selection.Y, width, height);
    }

    /// <summary>Scales a ratio rect down to fit bounds, then shifts it inside.</summary>
    private static Rect FitWithin(Rect rect, double ratio, Rect bounds)
    {
        double width = Math.Min(rect.Width, Math.Min(bounds.Width, bounds.Height * ratio));
        width = Math.Max(0, width);
        double height = ratio > 0 ? width / ratio : rect.Height;
        double x = Math.Clamp(rect.X, bounds.Left, Math.Max(bounds.Left, bounds.Right - width));
        double y = Math.Clamp(rect.Y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - height));
        return new Rect(x, y, width, height);
    }

    private static Rect Normalize(Point a, Point b)
        => new Rect(
            Math.Min(a.X, b.X),
            Math.Min(a.Y, b.Y),
            Math.Max(1, Math.Abs(a.X - b.X)),
            Math.Max(1, Math.Abs(a.Y - b.Y)));

    private static Point ClampPoint(Point p, Rect bounds)
        => new Point(
            Math.Clamp(p.X, bounds.Left, bounds.Right),
            Math.Clamp(p.Y, bounds.Top, bounds.Bottom));
}
