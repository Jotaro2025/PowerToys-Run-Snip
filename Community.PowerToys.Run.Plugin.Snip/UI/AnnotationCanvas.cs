// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Core.Annotations;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Drawing surface with creation, selection, move, resize, and delete support.
/// Annotations live in window (logical) coordinates; the mosaic samples the
/// captured bitmap through <see cref="SourceBitmap"/>.
/// </summary>
public sealed partial class AnnotationCanvas : FrameworkElement
{
    private static readonly Color SelectionColor = Color.FromRgb(72, 210, 110);
    private static readonly Typeface TextTypeface = new Typeface("Segoe UI");
    private readonly List<Point> _penPoints = new();
    private readonly Stack<Annotation> _redoStack = new();

    /// <summary>
    /// Rendered mosaic bitmaps keyed per annotation instance. Annotations are
    /// immutable records (edits create new instances), so the instance reference
    /// uniquely identifies region+effect+block size; entries die with the annotation.
    /// </summary>
    private readonly ConditionalWeakTable<MosaicAnnotation, StrongBox<WriteableBitmap>> _mosaicCache = new();

    private Point? _start;
    private bool _dragging;
    private Annotation? _livePreview;

    private AnnotationEditor.HandleKind? _editHandle;
    private Point _editStartPoint;
    private Annotation? _editSnapshot;
    private Rect _editStartBounds;
    private DateTime _lastClickUtc;
    private int _lastClickIndex = -1;

    private TextBox? _inlineTextBox;
    private int _inlineTextIndex = -1;

    /// <summary>Reusable BGRA overlay for mosaic tiles (avoids per-tile SolidColorBrush).</summary>
    private WriteableBitmap? _mosaicOverlay;

    /// <summary>Throttle mosaic drag invalidates (~1/frame).</summary>
    private DateTime _lastMosaicInvalidateUtc = DateTime.MinValue;

    private const int MosaicInvalidateMinMs = 16;

    public AnnotationCanvas()
    {
        Focusable = true;
    }

    public Color CurrentStroke { get; set; } = Color.FromRgb(238, 32, 77);

    public double CurrentStrokeWidth { get; set; } = 3.0;

    public string ActiveTool { get; set; } = ToolIds.Rect;

    public System.Windows.Media.Imaging.WriteableBitmap? SourceBitmap { get; set; }

    /// <summary>Offset of the source bitmap inside this canvas (logical units).</summary>
    public Point SourceOffset { get; set; }

    /// <summary>Logical-to-physical scale when sampling <see cref="SourceBitmap"/> (1.0 = 100% DPI).</summary>
    public double SourceDpiScale { get; set; } = 1.0;

    public MosaicEffectKind CurrentMosaicEffect { get; set; } = MosaicEffectKind.Pixelate;

    public List<Annotation> Items { get; } = new();

    public int? SelectedIndex { get; private set; }

    public int UndoLimit { get; set; } = 50;

    public event EventHandler<Annotation>? Committed;

    /// <summary>Raised when undo/redo availability changes. Argument is unused; query <see cref="UndoDepth"/> / <see cref="RedoDepth"/>.</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>Number of annotations that can still be undone (Items count).</summary>
    public int UndoDepth => Items.Count;

    /// <summary>Number of undone annotations that can be redone.</summary>
    public int RedoDepth => _redoStack.Count;

    public void Add(Annotation a)
    {
        _redoStack.Clear();
        Items.Add(a);
        if (Items.Count > UndoLimit)
        {
            Items.RemoveAt(0);
        }

        Committed?.Invoke(this, a);
        NotifyHistory();
        InvalidateVisual();
    }

    public bool Undo()
    {
        if (Items.Count == 0)
        {
            return false;
        }

        var removed = Items[Items.Count - 1];
        Items.RemoveAt(Items.Count - 1);
        _redoStack.Push(removed);
        if (SelectedIndex >= Items.Count)
        {
            SelectedIndex = null;
        }

        NotifyHistory();
        InvalidateVisual();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0)
        {
            return false;
        }

        Items.Add(_redoStack.Pop());
        if (Items.Count > UndoLimit)
        {
            Items.RemoveAt(0);
        }

        NotifyHistory();
        InvalidateVisual();
        return true;
    }

    public void DeleteSelected()
    {
        if (SelectedIndex is not int idx || idx < 0 || idx >= Items.Count)
        {
            return;
        }

        _redoStack.Push(Items[idx]);
        Items.RemoveAt(idx);
        SelectedIndex = null;
        NotifyHistory();
        InvalidateVisual();
    }

    private void NotifyHistory() => HistoryChanged?.Invoke(this, EventArgs.Empty);

    public void ClearSelection() => Select(null);

    public void Select(int? index)
    {
        SelectedIndex = index;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // A custom FrameworkElement only hit-tests where it draws. With no
        // committed annotations the surface is empty, so the first press inside
        // the selection fell through to the input catcher and no rectangle /
        // ellipse / pen stroke could ever start. A transparent full-surface
        // rectangle makes the whole canvas hit-testable.
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        RenderCore(drawingContext, includeChrome: true, allowMosaicPreview: true);
    }

    /// <summary>
    /// Draws only the annotations (no selection chrome). Used when rendering the
    /// final image offscreen. Always uses full-quality mosaic (export look).
    /// </summary>
    internal void RenderAnnotations(DrawingContext drawingContext)
    {
        RenderCore(drawingContext, includeChrome: false, allowMosaicPreview: false);
    }

    private void RenderCore(DrawingContext drawingContext, bool includeChrome, bool allowMosaicPreview)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            DrawAnnotation(drawingContext, Items[i], allowMosaicPreview);
            if (includeChrome && SelectedIndex == i)
            {
                DrawSelectionChrome(drawingContext, Items[i]);
            }
        }

        if (_livePreview != null)
        {
            DrawAnnotation(drawingContext, _livePreview, allowMosaicPreview);
        }
    }

    private void DrawSelectionChrome(DrawingContext drawingContext, Annotation a)
    {
        var bounds = AnnotationEditor.GetBounds(a);
        if (bounds.Width > 0)
        {
            var pen = new Pen(new SolidColorBrush(SelectionColor), 1.5);
            pen.DashStyle = new DashStyle(new double[] { 4, 3 }, 0);
            drawingContext.DrawRectangle(null, pen, bounds);
        }

        foreach (var (kind, center) in AnnotationEditor.GetHandleCenters(a))
        {
            var fill = kind is AnnotationEditor.HandleKind.StartPoint or AnnotationEditor.HandleKind.EndPoint
                ? new SolidColorBrush(Color.FromRgb(255, 200, 60))
                : new SolidColorBrush(Colors.White);
            var rect = new Rect(center.X - 4, center.Y - 4, 8, 8);
            drawingContext.DrawRectangle(fill, new Pen(new SolidColorBrush(SelectionColor), 1.2), rect);
        }
    }

    private void DrawAnnotation(DrawingContext drawingContext, Annotation a, bool allowMosaicPreview)
    {
        switch (a)
        {
            case PenAnnotation pen:
                if (pen.Points.Count < 2)
                {
                    return;
                }

                drawingContext.DrawGeometry(null, GetAnnotationPen(pen), CreatePolyline(pen.Points, false));
                break;
            case ArrowAnnotation arr:
                DrawArrow(drawingContext, arr);
                break;
            case LineAnnotation line:
                // The shared pen is already frozen with round caps; assigning them
                // here threw "Pen ... is in a read-only state" during render.
                drawingContext.DrawGeometry(null, GetAnnotationPen(line), CreatePolyline([line.Start, line.End], false));
                break;

            case HighlightAnnotation hi:
                {
                    var fill = Color.FromArgb(hi.FillAlpha, hi.Stroke.R, hi.Stroke.G, hi.Stroke.B);
                    drawingContext.DrawRectangle(GetFillBrush(hi, fill), null, hi.Rect);
                    break;
                }

            case StepAnnotation step:
                DrawStep(drawingContext, step);
                break;
            case RectAnnotation r:
                drawingContext.DrawRectangle(null, GetAnnotationPen(r), r.Rect);
                break;
            case EllipseAnnotation e:
                drawingContext.DrawEllipse(
                    null,
                    GetAnnotationPen(e),
                    new Point(e.Rect.X + (e.Rect.Width / 2), e.Rect.Y + (e.Rect.Height / 2)),
                    e.Rect.Width / 2,
                    e.Rect.Height / 2);
                break;
            case TextAnnotation t:
                {
                    var ft = new FormattedText(
                        t.Text,
                        CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        TextTypeface,
                        t.FontSize,
                        GetAnnotationBrush(t),
                        1.0);
                    drawingContext.DrawText(ft, t.Origin);
                    break;
                }

            case MosaicAnnotation m:
                if (SourceBitmap == null)
                {
                    return;
                }

                bool preview = allowMosaicPreview && ShouldPreviewMosaic(m);
                DrawMosaic(drawingContext, m, preview);
                break;
        }
    }

    /// <summary>
    /// Shared frozen pens/brushes keyed by (color, width). Annotations are immutable
    /// records, so the key fully identifies the visual; freezing also lets WPF
    /// skip per-render change tracking.
    /// </summary>
    private static readonly ConcurrentDictionary<(Color Stroke, double Width), Pen> SharedPens = new();

    private static readonly ConcurrentDictionary<Color, SolidColorBrush> SharedBrushes = new();

    private static Pen GetAnnotationPen(Annotation a)
    {
        return SharedPens.GetOrAdd((a.Stroke, a.StrokeWidth), static key =>
        {
            var pen = new Pen(GetFrozenBrush(key.Stroke), key.Width)
            {
                // Round joins/caps match the old per-annotation pens (pen strokes
                // used them explicitly; harmless for lines/rects).
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            return pen;
        });
    }

    private static SolidColorBrush GetFrozenBrush(Color color)
    {
        return SharedBrushes.GetOrAdd(color, static c =>
        {
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            return brush;
        });
    }

    private static SolidColorBrush GetAnnotationBrush(Annotation a)
        => GetFrozenBrush(a.Stroke);

    private static SolidColorBrush GetFillBrush(Annotation a, Color fill)
        => GetFrozenBrush(fill);

    private static StreamGeometry CreatePolyline(IReadOnlyList<Point> points, bool isFilled)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(points[0], isFilled, false);
            for (int i = 1; i < points.Count; i++)
            {
                // isStroked must be true or DrawGeometry draws nothing with a pen:
                // the segment is only part of the filled area, never of the stroke.
                ctx.LineTo(points[i], true, false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private void DrawArrow(DrawingContext dc, ArrowAnnotation a)
    {
        var pen = new Pen(new SolidColorBrush(a.Stroke), a.StrokeWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        dc.DrawGeometry(null, pen, CreatePolyline([a.Start, a.End], false));

        var dx = a.End.X - a.Start.X;
        var dy = a.End.Y - a.Start.Y;
        var len = Math.Sqrt((dx * dx) + (dy * dy));
        if (len < 1)
        {
            return;
        }

        var ux = dx / len;
        var uy = dy / len;
        const double headSize = 14.0;
        var back = new Point(a.End.X - (ux * headSize), a.End.Y - (uy * headSize));
        var perpX = -uy;
        var perpY = ux;
        const double headWidth = 8.0;
        var p1 = new Point(back.X + (perpX * headWidth), back.Y + (perpY * headWidth));
        var p2 = new Point(back.X - (perpX * headWidth), back.Y - (perpY * headWidth));
        var fill = new SolidColorBrush(a.Stroke);
        dc.DrawGeometry(fill, pen, CreatePolyline([p1, a.End, p2], true));
    }

    private void DrawStep(DrawingContext dc, StepAnnotation step)
    {
        var fill = new SolidColorBrush(step.Stroke);
        dc.DrawEllipse(fill, null, step.Center, step.Radius, step.Radius);
        var ft = new FormattedText(
            step.Number.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            TextTypeface,
            Math.Max(10, step.Radius),
            Brushes.White,
            1.0);
        var origin = new Point(
            step.Center.X - (ft.Width / 2),
            step.Center.Y - (ft.Height / 2));
        dc.DrawText(ft, origin);
    }
}
