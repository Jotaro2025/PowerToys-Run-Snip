// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Hit-testing, bounds, and in-place transforms for screenshot annotations.
/// </summary>
public static class AnnotationEditor
{
    public enum HandleKind
    {
        Body,
        TopLeft,
        Top,
        TopRight,
        Left,
        Right,
        BottomLeft,
        Bottom,
        BottomRight,
        StartPoint,
        EndPoint,
    }

    private const double HitTolerance = 8;
    private const double HandleSize = 8;
    private const double HandleHalf = HandleSize / 2;

    private static readonly Typeface TextTypeface = new Typeface("Segoe UI");

    // Measured text sizes keyed per annotation instance: annotations are
    // immutable, so text + font size are fixed for the instance and only
    // the UI culture can differ between calls (checked before reuse).
    // GetBounds/HitTest run on every render pass (selection chrome) and
    // every hit test; without this each one re-ran a FormattedText layout.
    // Entries die with the annotation, so the cache cannot grow unbounded.
    private static readonly ConditionalWeakTable<TextAnnotation, StrongBox<CachedTextSize>> TextSizeCache = new();

    public static Rect GetBounds(Annotation a)
    {
        switch (a)
        {
            case RectAnnotation r:
            case EllipseAnnotation e:
            case MosaicAnnotation m:
                Rect shapeRect = a switch
                {
                    RectAnnotation rr => rr.Rect,
                    EllipseAnnotation ee => ee.Rect,
                    MosaicAnnotation mm => mm.Rect,
                    _ => default,
                };
                return Pad(shapeRect, a.StrokeWidth);
            case ArrowAnnotation arr:
                {
                    Rect arrowRect = new Rect(
                        Math.Min(arr.Start.X, arr.End.X),
                        Math.Min(arr.Start.Y, arr.End.Y),
                        Math.Max(1, Math.Abs(arr.End.X - arr.Start.X)),
                        Math.Max(1, Math.Abs(arr.End.Y - arr.Start.Y)));
                    return Pad(arrowRect, a.StrokeWidth + 10);
                }

            case LineAnnotation line:
                {
                    Rect lineRect = new Rect(
                        Math.Min(line.Start.X, line.End.X),
                        Math.Min(line.Start.Y, line.End.Y),
                        Math.Max(1, Math.Abs(line.End.X - line.Start.X)),
                        Math.Max(1, Math.Abs(line.End.Y - line.Start.Y)));
                    return Pad(lineRect, a.StrokeWidth + 4);
                }

            case HighlightAnnotation hi:
                return Pad(hi.Rect, a.StrokeWidth);
            case StepAnnotation step:
                return new Rect(
                    step.Center.X - step.Radius - 2,
                    step.Center.Y - step.Radius - 2,
                    (step.Radius * 2) + 4,
                    (step.Radius * 2) + 4);
            case PenAnnotation pen:
                if (pen.Points.Count == 0)
                {
                    return default;
                }

                double minX = pen.Points[0].X, minY = pen.Points[0].Y;
                double maxX = minX, maxY = minY;
                foreach (var pt in pen.Points)
                {
                    minX = Math.Min(minX, pt.X);
                    minY = Math.Min(minY, pt.Y);
                    maxX = Math.Max(maxX, pt.X);
                    maxY = Math.Max(maxY, pt.Y);
                }

                return Pad(new Rect(minX, minY, maxX - minX, maxY - minY), pen.StrokeWidth);
            case TextAnnotation t:
                var size = EstimateTextSize(t);
                return new Rect(t.Origin.X - 4, t.Origin.Y - 2, size.Width + 8, size.Height + 4);
            default:
                return default;
        }
    }

    public static int HitTestAnnotations(IReadOnlyList<Annotation> items, Point p)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (HitTest(items[i], p))
            {
                return i;
            }
        }

        return -1;
    }

    public static bool HitTest(Annotation a, Point p)
    {
        switch (a)
        {
            case RectAnnotation r:
                return Inflate(r.Rect, HitTolerance).Contains(p);
            case EllipseAnnotation e:
                return Inflate(e.Rect, HitTolerance).Contains(p);
            case MosaicAnnotation m:
                return Inflate(m.Rect, HitTolerance).Contains(p);
            case ArrowAnnotation arr:
                return DistanceToSegment(p, arr.Start, arr.End) <= HitTolerance + arr.StrokeWidth;
            case LineAnnotation line:
                return DistanceToSegment(p, line.Start, line.End) <= HitTolerance + line.StrokeWidth;
            case HighlightAnnotation hi:
                return Inflate(hi.Rect, HitTolerance).Contains(p);
            case StepAnnotation step:
                return GetBounds(step).Contains(p);
            case PenAnnotation pen:
                for (int i = 1; i < pen.Points.Count; i++)
                {
                    if (DistanceToSegment(p, pen.Points[i - 1], pen.Points[i]) <= HitTolerance + pen.StrokeWidth)
                    {
                        return true;
                    }
                }

                return pen.Points.Count == 1 && Distance(p, pen.Points[0]) <= HitTolerance;
            case TextAnnotation t:
                return GetBounds(t).Contains(p);
            default:
                return false;
        }
    }

    public static HandleKind? HitTestHandle(Annotation a, Point p)
    {
        if (a is ArrowAnnotation arr)
        {
            if (InHandle(p, arr.Start))
            {
                return HandleKind.StartPoint;
            }

            if (InHandle(p, arr.End))
            {
                return HandleKind.EndPoint;
            }

            if (HitTest(arr, p))
            {
                return HandleKind.Body;
            }

            return null;
        }

        if (a is LineAnnotation line)
        {
            // Only the endpoints are handles (as drawn); the generic
            // bounds corners below would start a drag ApplyHandle
            // ignores — a dead drag that also swallows the click.
            if (InHandle(p, line.Start))
            {
                return HandleKind.StartPoint;
            }

            if (InHandle(p, line.End))
            {
                return HandleKind.EndPoint;
            }

            return HitTest(line, p) ? HandleKind.Body : null;
        }

        if (a is PenAnnotation or StepAnnotation)
        {
            // No resize handles are drawn for pen/step (GetHandleCenters
            // yields none) and ApplyHandle cannot resize them, so never
            // report a corner/edge handle: the click is a body move (or
            // a miss), not a dead resize drag.
            return HitTest(a, p) ? HandleKind.Body : null;
        }

        var b = GetBounds(a);
        if (b.Width <= 0)
        {
            return null;
        }

        var bc = Center(b);

        if (InHandle(p, new Point(b.X, b.Y)))
        {
            return HandleKind.TopLeft;
        }

        if (InHandle(p, new Point(b.Right, b.Y)))
        {
            return HandleKind.TopRight;
        }

        if (InHandle(p, new Point(b.X, b.Bottom)))
        {
            return HandleKind.BottomLeft;
        }

        if (InHandle(p, new Point(b.Right, b.Bottom)))
        {
            return HandleKind.BottomRight;
        }

        if (InHandle(p, new Point(bc.X, b.Y)))
        {
            return HandleKind.Top;
        }

        if (InHandle(p, new Point(bc.X, b.Bottom)))
        {
            return HandleKind.Bottom;
        }

        if (InHandle(p, new Point(b.X, bc.Y)))
        {
            return HandleKind.Left;
        }

        if (InHandle(p, new Point(b.Right, bc.Y)))
        {
            return HandleKind.Right;
        }

        if (HitTest(a, p))
        {
            return HandleKind.Body;
        }

        return null;
    }

    public static Annotation Move(Annotation a, Vector delta)
    {
        return a switch
        {
            RectAnnotation r => r with { Rect = Offset(r.Rect, delta) },
            EllipseAnnotation e => e with { Rect = Offset(e.Rect, delta) },
            MosaicAnnotation m => m with { Rect = Offset(m.Rect, delta) },
            ArrowAnnotation arr => arr with { Start = arr.Start + delta, End = arr.End + delta },
            LineAnnotation line => line with { Start = line.Start + delta, End = line.End + delta },
            HighlightAnnotation hi => hi with { Rect = Offset(hi.Rect, delta) },
            StepAnnotation step => step with { Center = step.Center + delta },
            PenAnnotation pen => pen with { Points = pen.Points.Select(pt => pt + delta).ToArray() },
            TextAnnotation t => t with { Origin = t.Origin + delta },
            _ => a,
        };
    }

    public static Annotation ApplyHandle(Annotation a, HandleKind handle, Point current, Rect startBounds)
    {
        if (a is ArrowAnnotation arr)
        {
            return handle switch
            {
                HandleKind.StartPoint => arr with { Start = current },
                HandleKind.EndPoint => arr with { End = current },
                _ => arr,
            };
        }

        if (a is LineAnnotation line)
        {
            return handle switch
            {
                HandleKind.StartPoint => line with { Start = current },
                HandleKind.EndPoint => line with { End = current },
                _ => line,
            };
        }

        if (a is PenAnnotation)
        {
            return a;
        }

        if (a is TextAnnotation text)
        {
            return ApplyTextHandle(text, handle, current, startBounds);
        }

        var rect = a switch
        {
            RectAnnotation r => r.Rect,
            EllipseAnnotation e => e.Rect,
            MosaicAnnotation m => m.Rect,
            HighlightAnnotation hi => hi.Rect,
            _ => startBounds,
        };

        double l = rect.X, t = rect.Y, r2 = rect.Right, b = rect.Bottom;
        switch (handle)
        {
            case HandleKind.TopLeft: l = current.X; t = current.Y; break;
            case HandleKind.Top: t = current.Y; break;
            case HandleKind.TopRight: r2 = current.X; t = current.Y; break;
            case HandleKind.Left: l = current.X; break;
            case HandleKind.Right: r2 = current.X; break;
            case HandleKind.BottomLeft: l = current.X; b = current.Y; break;
            case HandleKind.Bottom: b = current.Y; break;
            case HandleKind.BottomRight: r2 = current.X; b = current.Y; break;
            default: return a;
        }

        var next = Normalize(l, t, r2, b);
        return a switch
        {
            RectAnnotation rr => rr with { Rect = next },
            EllipseAnnotation ee => ee with { Rect = next },
            MosaicAnnotation mm => mm with { Rect = next },
            HighlightAnnotation hi => hi with { Rect = next },
            _ => a,
        };
    }

    public static IEnumerable<(HandleKind Kind, Point Center)> GetHandleCenters(Annotation a)
    {
        if (a is ArrowAnnotation arr)
        {
            yield return (HandleKind.StartPoint, arr.Start);
            yield return (HandleKind.EndPoint, arr.End);
            yield break;
        }

        if (a is LineAnnotation line)
        {
            yield return (HandleKind.StartPoint, line.Start);
            yield return (HandleKind.EndPoint, line.End);
            yield break;
        }

        if (a is StepAnnotation)
        {
            yield break;
        }

        if (a is PenAnnotation)
        {
            yield break;
        }

        foreach (var center in GetHandleCenters(GetBounds(a)))
        {
            yield return center;
        }
    }

    /// <summary>The eight resize-handle centers around <paramref name="bounds"/>.</summary>
    public static IEnumerable<(HandleKind Kind, Point Center)> GetHandleCenters(Rect bounds)
    {
        var c = Center(bounds);
        yield return (HandleKind.TopLeft, new Point(bounds.X, bounds.Y));
        yield return (HandleKind.Top, new Point(c.X, bounds.Y));
        yield return (HandleKind.TopRight, new Point(bounds.Right, bounds.Y));
        yield return (HandleKind.Left, new Point(bounds.X, c.Y));
        yield return (HandleKind.Right, new Point(bounds.Right, c.Y));
        yield return (HandleKind.BottomLeft, new Point(bounds.X, bounds.Bottom));
        yield return (HandleKind.Bottom, new Point(c.X, bounds.Bottom));
        yield return (HandleKind.BottomRight, new Point(bounds.Right, bounds.Bottom));
    }

    /// <summary>Center point of a rect. WPF's <see cref="Rect"/> has no Center member.</summary>
    public static Point Center(Rect r) => new(r.X + (r.Width / 2), r.Y + (r.Height / 2));

    public static bool SupportsResize(Annotation a)
        => a is RectAnnotation or EllipseAnnotation or MosaicAnnotation or HighlightAnnotation or TextAnnotation;

    private static Annotation ApplyTextHandle(TextAnnotation t, HandleKind handle, Point current, Rect startBounds)
    {
        if (!TryComputeTextHandle(t, handle, current, startBounds, out var newOrigin, out double newFontSize))
        {
            return t;
        }

        return t with
        {
            Origin = newOrigin,
            FontSize = newFontSize,
        };
    }

    /// <summary>
    /// Preview transform for a text resize-handle drag: drawing the
    /// unmodified annotation under uniform <paramref name="scale"/> +
    /// <paramref name="offset"/> (point' = scale·point + offset) matches
    /// where <see cref="ApplyHandle"/> will commit it — same clamped
    /// scale (0.3–3, font clamped to the preset range) and same origin anchoring — without
    /// minting a new annotation (and a new FormattedText layout) per
    /// mouse move. <paramref name="previewBounds"/> is
    /// <paramref name="startBounds"/> under the same transform, for
    /// drawing selection chrome outside the transform so handle size and
    /// dash pattern stay unscaled. The one deliberate approximation: the
    /// 4/2 DIP text padding scales with the preview, while the committed
    /// annotation keeps it fixed, so the background box can differ by a
    /// few DIPs at extreme scales; glyph size and origin are exact.
    /// Returns <c>false</c> for non-resize handles.
    /// </summary>
    public static bool TryGetTextHandlePreview(
        TextAnnotation t,
        HandleKind handle,
        Point current,
        Rect startBounds,
        out double scale,
        out Vector offset,
        out Rect previewBounds)
    {
        scale = 1;
        offset = default;
        previewBounds = startBounds;
        if (!TryComputeTextHandle(t, handle, current, startBounds, out var newOrigin, out double newFontSize))
        {
            return false;
        }

        // Effective scale after the font clamp: what the committed font
        // size actually grows by, which is what the preview must show.
        scale = newFontSize / t.FontSize;
        offset = new Vector(
            newOrigin.X - (scale * t.Origin.X),
            newOrigin.Y - (scale * t.Origin.Y));
        previewBounds = new Rect(
            (scale * startBounds.X) + offset.X,
            (scale * startBounds.Y) + offset.Y,
            scale * startBounds.Width,
            scale * startBounds.Height);
        return true;
    }

    /// <summary>
    /// The shared text-resize math: the origin and font size a handle
    /// drag implies. Corner handles scale isotropically from the
    /// tighter axis; edge handles scale from their own axis (the old
    /// tighter-axis rule made Right/Bottom outward drags do nothing —
    /// the unchanged axis pinned the scale at 1 — while Left/Top
    /// outward drags merely moved the text). The edge opposite the
    /// handle stays anchored, like shape resizing. Scale is clamped
    /// to 0.3–3 and the font to the preset range. False for
    /// Body/endpoint handles, which do not resize text, and for a
    /// degenerate stored font size.
    /// </summary>
    private static bool TryComputeTextHandle(
        TextAnnotation t,
        HandleKind handle,
        Point current,
        Rect startBounds,
        out Point newOrigin,
        out double newFontSize)
    {
        newOrigin = t.Origin;
        newFontSize = t.FontSize;
        if (!double.IsFinite(t.FontSize) || t.FontSize <= 0)
        {
            return false;
        }

        bool fromLeft = handle is HandleKind.TopLeft or HandleKind.Left or HandleKind.BottomLeft;
        bool fromRight = handle is HandleKind.TopRight or HandleKind.Right or HandleKind.BottomRight;
        bool fromTop = handle is HandleKind.TopLeft or HandleKind.Top or HandleKind.TopRight;
        bool fromBottom = handle is HandleKind.BottomLeft or HandleKind.Bottom or HandleKind.BottomRight;
        if (!fromLeft && !fromRight && !fromTop && !fromBottom)
        {
            return false;
        }

        double l = startBounds.X, tp = startBounds.Y, r2 = startBounds.Right, b = startBounds.Bottom;
        if (fromLeft)
        {
            l = current.X;
        }
        else if (fromRight)
        {
            r2 = current.X;
        }

        if (fromTop)
        {
            tp = current.Y;
        }
        else if (fromBottom)
        {
            b = current.Y;
        }

        var next = Normalize(l, tp, r2, b);
        var origSize = EstimateTextSize(t);
        double origW = Math.Max(1, origSize.Width + 8);
        double origH = Math.Max(1, origSize.Height + 4);
        double scaleW = next.Width / origW;
        double scaleH = next.Height / origH;
        bool horizontal = fromLeft || fromRight;
        bool vertical = fromTop || fromBottom;
        double scale = horizontal && vertical
            ? Math.Min(scaleW, scaleH)
            : horizontal ? scaleW : scaleH;
        scale = Math.Max(0.3, Math.Min(3.0, scale));

        // Clamp into the same range the font-size presets use: repeated
        // handle drags each scale up to 3x, so without a ceiling the
        // size grew unbounded (64 -> 192 -> 576), after which the
        // toolbar display (clamped to 96) and A+/A- stepping disagreed
        // with the annotation actually rendered/exported.
        newFontSize = TextFontSizes.Clamp(t.FontSize * scale);

        // Anchor the opposite edge: the scaled bounds keep the
        // start bounds' right/bottom when dragging from the left/top,
        // and their left/top otherwise. The effective (post-clamp)
        // scale decides the scaled size, matching the preview.
        double effectiveScale = newFontSize / t.FontSize;
        double boundsX = fromLeft
            ? startBounds.Right - (origW * effectiveScale)
            : startBounds.X;
        double boundsY = fromTop
            ? startBounds.Bottom - (origH * effectiveScale)
            : startBounds.Y;
        newOrigin = new Point(boundsX + 4, boundsY + 2);
        return true;
    }

    /// <summary>A cached text size plus the culture it was measured under.</summary>
    private readonly record struct CachedTextSize(CultureInfo Culture, Size Size);

    private static Size EstimateTextSize(TextAnnotation t)
    {
        var culture = CultureInfo.CurrentCulture;
        if (TextSizeCache.TryGetValue(t, out var box) && box.Value.Culture.Equals(culture))
        {
            return box.Value.Size;
        }

        var ft = new FormattedText(
            t.Text,
            culture,
            FlowDirection.LeftToRight,
            TextTypeface,
            t.FontSize,
            Brushes.White,
            1.0);
        var size = new Size(ft.Width, ft.Height);
        var cached = new CachedTextSize(culture, size);
        if (box == null)
        {
            TextSizeCache.Add(t, new StrongBox<CachedTextSize>(cached));
        }
        else
        {
            box.Value = cached;
        }

        return size;
    }

    private static Rect Pad(Rect r, double amount) => Inflate(r, amount);

    private static Rect Inflate(Rect r, double amount)
        => new(r.X - amount, r.Y - amount, Math.Max(1, r.Width + (amount * 2)), Math.Max(1, r.Height + (amount * 2)));

    private static Rect Offset(Rect r, Vector d) => new(r.X + d.X, r.Y + d.Y, r.Width, r.Height);

    private static Rect Normalize(double l, double t, double r2, double b)
    {
        double x = Math.Min(l, r2), y = Math.Min(t, b);
        double w = Math.Max(4, Math.Abs(r2 - l));
        double h = Math.Max(4, Math.Abs(b - t));
        return new Rect(x, y, w, h);
    }

    private static bool InHandle(Point p, Point center)
        => Math.Abs(p.X - center.X) <= HandleHalf + 2 && Math.Abs(p.Y - center.Y) <= HandleHalf + 2;

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        double lenSq = (dx * dx) + (dy * dy);
        if (lenSq < 0.001)
        {
            return Distance(p, a);
        }

        var t = Math.Clamp((((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / lenSq, 0, 1);
        var proj = new Point(a.X + (t * dx), a.Y + (t * dy));
        return Distance(p, proj);
    }

    private static double Distance(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
