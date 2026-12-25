// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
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
    private static readonly Color SelectionColor = Color.FromRgb(76, 194, 255);
    private static readonly Typeface TextTypeface = new Typeface("Segoe UI");
    private readonly List<Point> _penPoints = new();

    /// <summary>
    /// Command history (oldest first, newest last). Every mutation of
    /// <see cref="Items"/> goes through an <see cref="HistoryEntry"/> so undo
    /// restores the exact prior state — including z-order after a delete —
    /// and <see cref="UndoLimit"/> only truncates history, never annotations.
    /// </summary>
    private readonly List<HistoryEntry> _undoHistory = new();

    private readonly List<HistoryEntry> _redoHistory = new();

    /// <summary>
    /// Rendered mosaic bitmaps keyed per annotation instance. Annotations are
    /// immutable records (edits create new instances), so the instance reference
    /// identifies region+effect+block size; the sampled source bitmap and its
    /// pixel origin can still change under the same instance (scroll capture
    /// swaps <see cref="SourceBitmap"/>), so both are part of the cache key
    /// checked before reuse. Entries die with the annotation.
    /// </summary>
    private readonly ConditionalWeakTable<MosaicAnnotation, StrongBox<CachedMosaic>> _mosaicCache = new();

    // FormattedText layouts keyed per annotation instance, like the mosaic
    // cache: annotations are immutable, so text/number/font/brush are fixed
    // for the instance and only the render density (and UI culture) can
    // differ between passes — both are checked before reuse. Without this,
    // every render pass (each mouse move of any drag) re-ran text shaping
    // and layout for every text/step annotation on the canvas. Entries die
    // with the annotation; a live-preview instance simply misses once.
    private readonly ConditionalWeakTable<TextAnnotation, StrongBox<CachedTextLayout>> _textLayoutCache = new();

    private readonly ConditionalWeakTable<StepAnnotation, StrongBox<CachedTextLayout>> _stepLayoutCache = new();

    /// <summary>Arrowhead geometries keyed per annotation instance (see <see cref="_penGeometryCache"/>).</summary>
    private readonly ConditionalWeakTable<ArrowAnnotation, StreamGeometry> _arrowHeadCache = new();

    private int _undoLimit = 50;

    private Point? _start;
    private bool _dragging;
    private Annotation? _livePreview;

    // Live pen stroke: the preview annotation references _penPoints
    // directly (no per-move ToArray copy); the committed annotation gets
    // its own array snapshot on mouse-up. _penMinDistance is the thinning
    // threshold, grown each time the point cap forces a decimation.
    private PenAnnotation? _livePenPreview;
    private double _penMinDistance;

    private AnnotationEditor.HandleKind? _editHandle;
    private Point _editStartPoint;
    private Annotation? _editSnapshot;
    private int _editIndex = -1;
    private Rect _editStartBounds;

    // Body-drag translation preview: Items is not mutated during the drag,
    // RenderCore draws the dragged annotation under this transform, and
    // FinishDrag applies Move(snapshot, delta) once. Mutating Items per
    // mouse-move created a new annotation instance each frame, invalidating
    // every per-instance cache (pen geometry, text layout, arrowhead) and
    // copying pen point arrays. Mosaic is excluded: it must resample at the
    // new rect, so it keeps the live-mutation path.
    private Vector _editDelta;

    // Text resize-handle preview, same idea as the body translation
    // above: Items is not mutated during the drag, RenderCore draws the
    // snapshot under this uniform scale + offset (replicating
    // ApplyTextHandle's clamped isotropic scale and origin anchoring via
    // AnnotationEditor.TryGetTextHandlePreview), and FinishDrag commits
    // one ApplyHandle at the release point. Mutating Items per move
    // minted a new TextAnnotation each frame, invalidating its cached
    // FormattedText layout and re-shaping the text on every mouse move.
    private double _editTextScale = 1;
    private Vector _editTextOffset;
    private Rect _editTextPreviewBounds;

    // Last drag point seen (begin/move), so a commit that arrives
    // without a final point still applies the previewed position.
    private Point _editCurrentPoint;

    private bool IsBodyDragTransformActive =>
        _dragging
        && _editHandle == AnnotationEditor.HandleKind.Body
        && _editSnapshot is not null and not MosaicAnnotation;

    private bool IsTextHandlePreviewActive =>
        _dragging
        && _editHandle is not null and not AnnotationEditor.HandleKind.Body
        && _editSnapshot is TextAnnotation;

    private DateTime _lastClickUtc;
    private int _lastClickIndex = -1;

    private TextBox? _inlineTextBox;
    private int _inlineTextIndex = -1;

    // Style captured for the inline edit in flight. Editing existing
    // text starts from that annotation's own stroke/background (not
    // whatever the toolbar currently shows), so opening the editor and
    // committing unchanged is a true no-op instead of a silent recolor;
    // toolbar color/background changes during the edit update these
    // (and the editor's visuals) and are captured on commit.
    private Color _inlineStroke;
    private bool _inlineBackgroundEnabled;
    private Color _inlineBackgroundColor = Colors.Black;
    private double _inlineBackgroundOpacity = 0.55;

    /// <summary>Reusable BGRA overlay for mosaic tiles (avoids per-tile SolidColorBrush).</summary>
    private WriteableBitmap? _mosaicOverlay;

    /// <summary>Throttle mosaic drag invalidates (~1/frame).</summary>
    private DateTime _lastMosaicInvalidateUtc = DateTime.MinValue;

    private const int MosaicInvalidateMinMs = 16;

    public AnnotationCanvas()
    {
        Focusable = true;
    }

    private Color _currentStroke = Color.FromRgb(238, 32, 77);

    private double _currentStrokeWidth = 3.0;

    /// <summary>
    /// Stroke color for new annotations. While the Select tool has an
    /// annotation selected, changing it also recolors that annotation
    /// (one undoable modify); with any other tool it only affects the
    /// next annotation drawn.
    /// </summary>
    public Color CurrentStroke
    {
        get => _currentStroke;
        set
        {
            if (_inlineTextBox != null)
            {
                // Recoloring while the inline editor is open restyles the
                // text being edited (captured on commit), never the
                // annotation underneath it — restyling that one here and
                // again on commit split one recolor into two undo steps
                // and left the editor showing the old color. This runs
                // even when value equals the current stroke: editing a
                // red text while blue is current and clicking the blue
                // chip is an explicit recolor, not a no-op.
                _currentStroke = value;
                _inlineStroke = value;
                var brush = GetFrozenBrush(value);
                _inlineTextBox.Foreground = brush;
                _inlineTextBox.CaretBrush = brush;
                return;
            }

            if (_currentStroke == value)
            {
                return;
            }

            _currentStroke = value;

            if (!_dragging
                && ActiveTool == ToolIds.Select
                && SelectedIndex is int idx
                && idx >= 0 && idx < Items.Count
                && Items[idx].Stroke != value)
            {
                ModifyAt(idx, WithStroke(Items[idx], value));
            }
        }
    }

    /// <summary>
    /// Stroke width for new annotations; like <see cref="CurrentStroke"/>,
    /// changing it with the Select tool active restyles the selection
    /// (except text/mosaic, whose size is not stroke-driven) as one
    /// undoable modify.
    /// </summary>
    public double CurrentStrokeWidth
    {
        get => _currentStrokeWidth;
        set
        {
            if (_currentStrokeWidth.Equals(value))
            {
                return;
            }

            _currentStrokeWidth = value;
            if (!_dragging
                && _inlineTextBox == null
                && ActiveTool == ToolIds.Select
                && SelectedIndex is int idx
                && idx >= 0 && idx < Items.Count
                && Items[idx] is not TextAnnotation
                && !Items[idx].StrokeWidth.Equals(value))
            {
                ModifyAt(idx, WithStrokeWidth(Items[idx], value));
            }
        }
    }

    public string ActiveTool { get; set; } = ToolIds.Rect;

    private bool _textBackgroundEnabled;

    /// <summary>
    /// Whether new text annotations capture a rounded background.
    /// Toggling it while the inline editor is open restyles the text
    /// being edited live (editor background and the value captured on
    /// commit move together).
    /// </summary>
    public bool TextBackgroundEnabled
    {
        get => _textBackgroundEnabled;
        set
        {
            _textBackgroundEnabled = value;
            if (_inlineTextBox != null)
            {
                _inlineBackgroundEnabled = value;
                _inlineTextBox.Background = InlineTextBackgroundBrush();
                return;
            }

            if (!_dragging
                && ActiveTool == ToolIds.Select
                && SelectedIndex is int idx
                && idx >= 0 && idx < Items.Count
                && Items[idx] is TextAnnotation selectedText)
            {
                Color? nextBg = value ? _textBackgroundColor : null;
                if (selectedText.BackgroundColor != nextBg)
                {
                    ModifyAt(idx, selectedText with
                    {
                        BackgroundColor = nextBg,
                        BackgroundOpacity = _textBackgroundOpacity,
                    });
                }
            }
        }
    }

    private Color _textBackgroundColor = Colors.Black;

    /// <summary>
    /// Background color captured by new text annotations. Changing it
    /// while the inline editor is open restyles the text being edited
    /// live, like <see cref="TextBackgroundEnabled"/> — otherwise the
    /// editor preview and the captured commit value disagreed.
    /// </summary>
    public Color TextBackgroundColor
    {
        get => _textBackgroundColor;
        set
        {
            _textBackgroundColor = value;
            if (_inlineTextBox != null)
            {
                _inlineBackgroundColor = value;
                _inlineTextBox.Background = InlineTextBackgroundBrush();
            }
        }
    }

    private double _textBackgroundOpacity = 0.55;

    /// <summary>
    /// Background opacity (0-1) captured by new text annotations;
    /// non-finite values are ignored and the range is clamped, so a
    /// bogus caller value cannot be stored onto an annotation.
    /// Changing it while editing restyles the editor live (see
    /// <see cref="TextBackgroundColor"/>).
    /// </summary>
    public double TextBackgroundOpacity
    {
        get => _textBackgroundOpacity;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            _textBackgroundOpacity = Math.Clamp(value, 0, 1);
            if (_inlineTextBox != null)
            {
                _inlineBackgroundOpacity = _textBackgroundOpacity;
                _inlineTextBox.Background = InlineTextBackgroundBrush();
            }
        }
    }

    private double _currentFontSize = TextFontSizes.Default;

    /// <summary>
    /// Font size for the next text annotation. Like <see cref="CurrentStroke"/>,
    /// changing it with the Select tool active restyles a selected text
    /// annotation (one undoable modify); while inline text editing is open
    /// it resizes the editor instead, and the size is captured onto the
    /// annotation on commit so export renders identically.
    /// </summary>
    public double CurrentFontSize
    {
        get => _currentFontSize;
        set => SetCurrentFontSize(value, restyleSelection: true);
    }

    /// <summary>Raised when <see cref="CurrentFontSize"/> changes (toolbar display sync).</summary>
    public event EventHandler<double>? FontSizeChanged;

    /// <summary>
    /// True while the inline text editor is open. The overlay window checks
    /// this before every whole-image shortcut: while editing, Enter commits
    /// the text, Esc cancels the edit, and Delete / Ctrl+C/Z/Y/S belong to
    /// the text box instead of the image.
    /// </summary>
    internal bool IsInlineTextEditing => _inlineTextBox != null;

    /// <summary>
    /// Steps the font size through the presets, starting from the size the
    /// user is looking at: the inline editor's, else a selected text
    /// annotation's, else <see cref="CurrentFontSize"/>. Returns the new size.
    /// </summary>
    internal double AdjustFontSize(int steps)
    {
        double basis = _inlineTextBox?.FontSize
            ?? (SelectedIndex is int idx && idx >= 0 && idx < Items.Count
                && Items[idx] is TextAnnotation selected
                ? selected.FontSize
                : _currentFontSize);
        double next = TextFontSizes.Step(basis, steps);
        if (_inlineTextBox != null)
        {
            _inlineTextBox.FontSize = next;
            SetCurrentFontSize(next, restyleSelection: false);
        }
        else
        {
            SetCurrentFontSize(next, restyleSelection: true);
        }

        return next;
    }

    private void SetCurrentFontSize(double value, bool restyleSelection)
    {
        double clamped = TextFontSizes.Clamp(value);
        if (!_currentFontSize.Equals(clamped))
        {
            _currentFontSize = clamped;
            FontSizeChanged?.Invoke(this, clamped);
        }

        // The open editor shows (and commits) its own FontSize, so a
        // size change that only updated the toolbar display would
        // silently not apply to the text being typed. AdjustFontSize
        // sets the editor first and lands here with the same value.
        if (_inlineTextBox != null && !_inlineTextBox.FontSize.Equals(clamped))
        {
            _inlineTextBox.FontSize = clamped;
        }

        if (restyleSelection
            && !_dragging
            && _inlineTextBox == null
            && ActiveTool == ToolIds.Select
            && SelectedIndex is int idx
            && idx >= 0 && idx < Items.Count
            && Items[idx] is TextAnnotation text
            && !text.FontSize.Equals(clamped))
        {
            ModifyAt(idx, text with { FontSize = clamped });
        }
    }

    public System.Windows.Media.Imaging.WriteableBitmap? SourceBitmap { get; set; }

    /// <summary>Offset of the source bitmap inside this canvas (logical units).</summary>
    public Point SourceOffset { get; set; }

    /// <summary>Logical-to-physical scale when sampling <see cref="SourceBitmap"/> (1.0 = 100% DPI).</summary>
    public double SourceDpiScale { get; set; } = 1.0;

    private MosaicEffectKind _currentMosaicEffect = MosaicEffectKind.Pixelate;

    public MosaicEffectKind CurrentMosaicEffect
    {
        get => _currentMosaicEffect;
        set
        {
            _currentMosaicEffect = value;
            if (!_dragging
                && _inlineTextBox == null
                && ActiveTool == ToolIds.Select
                && SelectedIndex is int idx
                && idx >= 0 && idx < Items.Count
                && Items[idx] is MosaicAnnotation selectedMosaic
                && selectedMosaic.Effect != value)
            {
                ModifyAt(idx, selectedMosaic with { Effect = value });
            }
        }
    }

    public List<Annotation> Items { get; } = new();

    public int? SelectedIndex { get; private set; }

    /// <summary>The currently selected annotation, or null when nothing is selected.</summary>
    public Annotation? SelectedAnnotation
        => SelectedIndex is int idx && idx >= 0 && idx < Items.Count ? Items[idx] : null;

    /// <summary>Raised whenever the selected annotation or its style changes.</summary>
    public event EventHandler<Annotation?>? SelectedAnnotationChanged;

    /// <summary>
    /// Maximum number of undoable operations kept. Exceeding it drops the
    /// oldest history entries only — annotations themselves are never
    /// removed to satisfy the limit. Values below 0 are treated as 0
    /// (history disabled).
    /// </summary>
    public int UndoLimit
    {
        get => _undoLimit;
        set
        {
            _undoLimit = Math.Max(0, value);
            TrimHistory(_undoHistory);
            TrimHistory(_redoHistory);
        }
    }

    /// <summary>Raised when undo/redo availability changes. Argument is unused; query <see cref="UndoDepth"/> / <see cref="RedoDepth"/>.</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>Number of operations that can still be undone.</summary>
    public int UndoDepth => _undoHistory.Count;

    /// <summary>Number of undone operations that can be redone.</summary>
    public int RedoDepth => _redoHistory.Count;

    /// <summary>
    /// True while a draw / move / resize drag is in flight. History and
    /// delete operations are refused in this state: the drag mutates
    /// <see cref="Items"/> live from a snapshot (select edit) or holds an
    /// uncommitted preview (draw), so undoing underneath it would corrupt
    /// the index/snapshot the drag commits against on mouse-up. This is
    /// the authoritative guard for both Ctrl+Z / Ctrl+Y and the toolbar
    /// Undo/Redo buttons, which all funnel into <see cref="Undo"/> /
    /// <see cref="Redo"/>.
    /// </summary>
    internal bool IsDragInProgress => _dragging;

    public void Add(Annotation a)
    {
        ArgumentNullException.ThrowIfNull(a);
        int index = Items.Count;
        Items.Add(a);
        Record(new HistoryEntry(HistoryKind.Add, index, Before: null, After: a));
        NotifyHistory();
        InvalidateVisual();
    }

    public bool Undo()
    {
        // Refused while inline text editing is open (toolbar button is
        // mouse-reachable then): undoing underneath the editor can
        // remove/replace the annotation being edited, leaving the
        // editor's index pointing at a different annotation that the
        // commit would then overwrite. Commit or cancel first.
        if (_dragging || _inlineTextBox != null || _undoHistory.Count == 0)
        {
            return false;
        }

        var entry = PopLast(_undoHistory);
        Apply(entry, undo: true);
        _redoHistory.Add(entry);
        TrimHistory(_redoHistory);
        NotifyHistory();
        NotifySelectionChanged();
        InvalidateVisual();
        return true;
    }

    public bool Redo()
    {
        if (_dragging || _inlineTextBox != null || _redoHistory.Count == 0)
        {
            return false;
        }

        var entry = PopLast(_redoHistory);
        Apply(entry, undo: false);
        _undoHistory.Add(entry);
        TrimHistory(_undoHistory);
        NotifyHistory();
        NotifySelectionChanged();
        InvalidateVisual();
        return true;
    }

    public void DeleteSelected()
    {
        // Same drag guard as Undo/Redo: deleting mid-drag (Delete key
        // while the mouse is down) would shift the edit index. The
        // inline-edit guard keeps the annotation being edited (and its
        // index) stable until commit/cancel.
        if (_dragging || _inlineTextBox != null
            || SelectedIndex is not int idx || idx < 0 || idx >= Items.Count)
        {
            return;
        }

        RemoveAt(idx);
    }

    /// <summary>
    /// Removes the annotation at <paramref name="index"/> as one undoable
    /// operation; undo re-inserts it at the same index (original z-order).
    /// </summary>
    internal void RemoveAt(int index)
    {
        var removed = Items[index];
        Items.RemoveAt(index);
        AdjustSelectionForRemove(index);
        Record(new HistoryEntry(HistoryKind.Remove, index, Before: removed, After: null));
        NotifyHistory();
        NotifySelectionChanged();
        InvalidateVisual();
    }

    /// <summary>
    /// Replaces the annotation at <paramref name="index"/> with
    /// <paramref name="replacement"/> (move/resize/recolor/text edit) as one
    /// undoable operation. No-ops when the replacement is equal to the
    /// current annotation, so a drag that ends where it started leaves no
    /// history entry.
    /// </summary>
    internal void ModifyAt(int index, Annotation replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        var before = Items[index];
        if (ReferenceEquals(before, replacement) || before.Equals(replacement))
        {
            Items[index] = replacement;
            return;
        }

        Items[index] = replacement;
        Record(new HistoryEntry(HistoryKind.Modify, index, before, replacement));
        NotifyHistory();
        if (SelectedIndex == index)
        {
            NotifySelectionChanged();
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Replaces all annotations after a whole-canvas transform (rotation/flip)
    /// and clears undo/redo history so prior un-transformed snapshots cannot
    /// be restored onto the rotated bitmap.
    /// </summary>
    internal void ReplaceAllTransformed(System.Collections.Generic.IEnumerable<Annotation> transformed)
    {
        ArgumentNullException.ThrowIfNull(transformed);
        Items.Clear();
        Items.AddRange(transformed);
        SelectedIndex = null;
        _undoHistory.Clear();
        _redoHistory.Clear();
        NotifyHistory();
        NotifySelectionChanged();
        InvalidateVisual();
    }

    private enum HistoryKind
    {
        Add,
        Remove,
        Modify,
    }

    /// <summary>
    /// One undoable mutation. Annotations are immutable records, so holding
    /// the before/after snapshots is enough to invert the operation exactly.
    /// </summary>
    private sealed record HistoryEntry(HistoryKind Kind, int Index, Annotation? Before, Annotation? After);

    private void Record(HistoryEntry entry)
    {
        _redoHistory.Clear();
        _undoHistory.Add(entry);
        TrimHistory(_undoHistory);
    }

    private void TrimHistory(List<HistoryEntry> history)
    {
        int excess = history.Count - _undoLimit;
        if (excess > 0)
        {
            history.RemoveRange(0, excess);
        }
    }

    private static HistoryEntry PopLast(List<HistoryEntry> history)
    {
        var entry = history[history.Count - 1];
        history.RemoveAt(history.Count - 1);
        return entry;
    }

    private void Apply(HistoryEntry entry, bool undo)
    {
        switch (entry.Kind)
        {
            case HistoryKind.Add when undo:
                RemoveForHistory(entry.Index);
                break;
            case HistoryKind.Add:
                InsertForHistory(entry.Index, entry.After!);
                break;
            case HistoryKind.Remove when undo:
                InsertForHistory(entry.Index, entry.Before!);
                break;
            case HistoryKind.Remove:
                RemoveForHistory(entry.Index);
                break;
            case HistoryKind.Modify:
                if (entry.Index >= 0 && entry.Index < Items.Count)
                {
                    Items[entry.Index] = (undo ? entry.Before : entry.After)!;
                }

                break;
        }
    }

    private void InsertForHistory(int index, Annotation annotation)
    {
        int clamped = Math.Clamp(index, 0, Items.Count);
        Items.Insert(clamped, annotation);
        if (SelectedIndex is int selected && selected >= clamped)
        {
            SelectedIndex = selected + 1;
        }
    }

    private void RemoveForHistory(int index)
    {
        if (index < 0 || index >= Items.Count)
        {
            return;
        }

        Items.RemoveAt(index);
        AdjustSelectionForRemove(index);
    }

    private void AdjustSelectionForRemove(int removedIndex)
    {
        if (SelectedIndex is int selected)
        {
            SelectedIndex = selected == removedIndex
                ? null
                : selected > removedIndex ? selected - 1 : selected;
        }
    }

    private static Annotation WithStroke(Annotation a, Color stroke) => a switch
    {
        PenAnnotation pen => pen with { Stroke = stroke },
        ArrowAnnotation arrow => arrow with { Stroke = stroke },
        LineAnnotation line => line with { Stroke = stroke },
        RectAnnotation rect => rect with { Stroke = stroke },
        EllipseAnnotation ellipse => ellipse with { Stroke = stroke },
        HighlightAnnotation highlight => highlight with { Stroke = stroke },
        StepAnnotation step => step with { Stroke = stroke },
        TextAnnotation text => text with { Stroke = stroke },
        MosaicAnnotation mosaic => mosaic with { Stroke = stroke },
        _ => a,
    };

    private static Annotation WithStrokeWidth(Annotation a, double width) => a switch
    {
        PenAnnotation pen => pen with { StrokeWidth = width },
        ArrowAnnotation arrow => arrow with { StrokeWidth = width },
        LineAnnotation line => line with { StrokeWidth = width },
        RectAnnotation rect => rect with { StrokeWidth = width },
        EllipseAnnotation ellipse => ellipse with { StrokeWidth = width },
        HighlightAnnotation highlight => highlight with { StrokeWidth = width },
        StepAnnotation step => step with { StrokeWidth = width, Radius = Math.Max(12, (width * 3) + 8) },
        TextAnnotation text => text with { StrokeWidth = width },
        MosaicAnnotation mosaic => mosaic with { StrokeWidth = width, BlockSize = MosaicBlockSizeFromStroke(width) },
        _ => a,
    };

    private void NotifyHistory() => HistoryChanged?.Invoke(this, EventArgs.Empty);

    private void NotifySelectionChanged() => SelectedAnnotationChanged?.Invoke(this, SelectedAnnotation);

    public void ClearSelection() => Select(null);

    public void Select(int? index)
    {
        SelectedIndex = index;
        NotifySelectionChanged();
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

        // Actual display density for FormattedText hinting/measuring, not
        // a hardcoded 1.0: at 150%/200% scaling the 1.0 value mis-hints
        // glyphs and slightly mis-measures the text background box.
        double pixelsPerDip = NormalizePixelsPerDip(
            VisualTreeHelper.GetDpi(this).PixelsPerDip,
            SourceDpiScale);
        RenderCore(drawingContext, includeChrome: true, allowMosaicPreview: true, pixelsPerDip);
    }

    /// <summary>
    /// Draws only the annotations (no selection chrome). Used when rendering the
    /// final image offscreen. Always uses full-quality mosaic (export look).
    /// </summary>
    /// <param name="drawingContext">Target context (export transform already pushed).</param>
    /// <param name="pixelsPerDip">
    /// Effective device pixels per DIP of the export render (the DIP→pixel
    /// scale the caller pushed as a transform). Zero/invalid falls back to
    /// <see cref="SourceDpiScale"/>, which the editor keeps equal to that
    /// same scale, so existing callers stay correct.
    /// </param>
    internal void RenderAnnotations(DrawingContext drawingContext, double pixelsPerDip = 0)
    {
        RenderCore(
            drawingContext,
            includeChrome: false,
            allowMosaicPreview: false,
            NormalizePixelsPerDip(pixelsPerDip, SourceDpiScale));
    }

    /// <summary>
    /// Picks a usable FormattedText pixels-per-DIP: the preferred value
    /// when it is a sane density, else the fallback, else 1.0. Clamped so
    /// a bogus scale can never produce degenerate text layout.
    /// </summary>
    internal static double NormalizePixelsPerDip(double preferred, double fallback)
    {
        double value = IsSanePixelsPerDip(preferred)
            ? preferred
            : IsSanePixelsPerDip(fallback) ? fallback : 1.0;
        return Math.Clamp(value, 0.25, 8.0);
    }

    private static bool IsSanePixelsPerDip(double value)
        => double.IsFinite(value) && value > 0.05 && value < 32;

    private void RenderCore(
        DrawingContext drawingContext,
        bool includeChrome,
        bool allowMosaicPreview,
        double pixelsPerDip)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            bool bodyTransformed = includeChrome && IsBodyDragTransformActive && i == _editIndex;
            bool textTransformed = includeChrome && IsTextHandlePreviewActive && i == _editIndex;
            if (bodyTransformed)
            {
                drawingContext.PushTransform(new TranslateTransform(_editDelta.X, _editDelta.Y));
            }
            else if (textTransformed)
            {
                drawingContext.PushTransform(new MatrixTransform(
                    _editTextScale, 0, 0, _editTextScale, _editTextOffset.X, _editTextOffset.Y));
            }

            DrawAnnotation(drawingContext, Items[i], allowMosaicPreview, pixelsPerDip);
            if (includeChrome && SelectedIndex == i && !textTransformed)
            {
                // Body drag: chrome rides the translation with the
                // annotation. Text preview: chrome is drawn after the
                // pop below, unscaled, around the preview bounds —
                // inside the scale transform the handles and dashes
                // would grow/shrink with the text.
                DrawSelectionChrome(drawingContext, Items[i]);
            }

            if (bodyTransformed || textTransformed)
            {
                drawingContext.Pop();
            }

            if (textTransformed && SelectedIndex == i)
            {
                DrawSelectionChrome(drawingContext, Items[i], _editTextPreviewBounds);
            }
        }

        if (_livePreview != null)
        {
            DrawAnnotation(drawingContext, _livePreview, allowMosaicPreview, pixelsPerDip);
        }
    }

    // Selection chrome visuals are constant: build once, frozen, instead
    // of allocating pens/brushes on every render pass.
    private static readonly Pen SelectionBoundsPen = CreateFrozenPen(
        SelectionColor,
        1.5,
        new DashStyle(new double[] { 4, 3 }, 0));

    private static readonly Pen SelectionHandlePen = CreateFrozenPen(SelectionColor, 1.2, null);

    private static readonly SolidColorBrush SelectionHandleFill = CreateFrozenBrush(Colors.White);

    private static readonly SolidColorBrush SelectionEndpointFill =
        CreateFrozenBrush(Color.FromRgb(255, 200, 60));

    private static Pen CreateFrozenPen(Color color, double width, DashStyle? dash)
    {
        var pen = new Pen(CreateFrozenBrush(color), width);
        if (dash != null)
        {
            dash.Freeze();
            pen.DashStyle = dash;
        }

        pen.Freeze();
        return pen;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void DrawSelectionChrome(DrawingContext drawingContext, Annotation a)
        => DrawSelectionChrome(drawingContext, a, boundsOverride: null);

    /// <summary>
    /// Selection chrome; with <paramref name="boundsOverride"/> (the text
    /// resize preview) the bounds and the eight handle centers come from
    /// that rect instead of the annotation's current bounds.
    /// </summary>
    private void DrawSelectionChrome(DrawingContext drawingContext, Annotation a, Rect? boundsOverride)
    {
        var bounds = boundsOverride ?? AnnotationEditor.GetBounds(a);
        if (bounds.Width > 0)
        {
            drawingContext.DrawRectangle(null, SelectionBoundsPen, bounds);
        }

        var centers = boundsOverride is Rect preview
            ? AnnotationEditor.GetHandleCenters(preview)
            : AnnotationEditor.GetHandleCenters(a);
        foreach (var (kind, center) in centers)
        {
            var fill = kind is AnnotationEditor.HandleKind.StartPoint or AnnotationEditor.HandleKind.EndPoint
                ? SelectionEndpointFill
                : SelectionHandleFill;
            var rect = new Rect(center.X - 4, center.Y - 4, 8, 8);
            drawingContext.DrawRectangle(fill, SelectionHandlePen, rect);
        }
    }

    private void DrawAnnotation(
        DrawingContext drawingContext,
        Annotation a,
        bool allowMosaicPreview,
        double pixelsPerDip)
    {
        switch (a)
        {
            case PenAnnotation pen:
                if (pen.Points.Count < 2)
                {
                    return;
                }

                DrawPen(drawingContext, pen);
                break;
            case ArrowAnnotation arr:
                DrawArrow(drawingContext, arr);
                break;
            case LineAnnotation line:
                // DrawLine with the shared round-cap pen renders identically
                // to a two-point polyline geometry, without allocating a
                // point array + StreamGeometry on every render pass.
                drawingContext.DrawLine(GetAnnotationPen(line), line.Start, line.End);
                break;

            case HighlightAnnotation hi:
                {
                    var fill = Color.FromArgb(hi.FillAlpha, hi.Stroke.R, hi.Stroke.G, hi.Stroke.B);
                    drawingContext.DrawRectangle(GetFillBrush(hi, fill), null, hi.Rect);
                    break;
                }

            case StepAnnotation step:
                DrawStep(drawingContext, step, pixelsPerDip);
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
                    // One cached layout serves both the background measure
                    // and the draw (the brush does not affect metrics); this
                    // used to build two FormattedTexts per render pass.
                    var ft = GetTextLayout(t, pixelsPerDip);
                    if (t.BackgroundColor is Color background)
                    {
                        var bgRect = new Rect(
                            t.Origin.X - 4,
                            t.Origin.Y - 2,
                            ft.Width + 8,
                            ft.Height + 4);
                        var bgColor = Color.FromArgb(
                            (byte)Math.Round(Math.Clamp(t.BackgroundOpacity, 0, 1) * 255),
                            background.R,
                            background.G,
                            background.B);
                        drawingContext.DrawRoundedRectangle(GetFrozenBrush(bgColor), null, bgRect, 4, 4);
                    }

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
    /// skip per-render change tracking. Both caches are bounded LRU: the
    /// custom color picker / width slider can mint unbounded distinct keys
    /// over a long session, and an unbounded static cache would retain a
    /// frozen Freezable for every one of them for the process lifetime.
    /// </summary>
    internal const int MaxSharedPens = 128;

    internal const int MaxSharedBrushes = 256;

    private static readonly BoundedLruCache<(Color Stroke, double Width), Pen> SharedPens =
        new(MaxSharedPens);

    private static readonly BoundedLruCache<Color, SolidColorBrush> SharedBrushes =
        new(MaxSharedBrushes);

    /// <summary>
    /// Thread-safe bounded LRU cache. The factory runs under the lock, so
    /// it must be cheap and must not re-enter the same cache (the pen
    /// factory only touches the brush cache, a different lock).
    /// </summary>
    internal sealed class BoundedLruCache<TKey, TValue>
        where TKey : notnull
    {
        private readonly object _gate = new();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = new();
        private readonly LinkedList<(TKey Key, TValue Value)> _order = new();
        private readonly int _capacity;

        internal BoundedLruCache(int capacity)
        {
            _capacity = Math.Max(1, capacity);
        }

        internal int Count
        {
            get
            {
                lock (_gate)
                {
                    return _map.Count;
                }
            }
        }

        internal TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    return node.Value.Value;
                }

                TValue value = factory(key);
                var added = _order.AddFirst((key, value));
                _map[key] = added;
                while (_map.Count > _capacity && _order.Last is { } last)
                {
                    _order.RemoveLast();
                    _map.Remove(last.Value.Key);
                }

                return value;
            }
        }
    }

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

    /// <summary>
    /// Hard cap on points in one pen stroke. Mouse-move can fire hundreds
    /// of times a second; without thinning + a cap, every move rebuilt an
    /// O(n) geometry and copied an O(n) array, so a long stroke cost
    /// O(n²) before it was even committed. At the cap the stroke is
    /// decimated (every other point dropped, shape preserved at coarser
    /// resolution) and drawing continues — the stroke never truncates.
    /// </summary>
    internal const int MaxPenPoints = 2048;

    /// <summary>Initial thinning distance (DIP) for a stroke of the given width.</summary>
    internal static double InitialPenMinDistance(double strokeWidth)
        => Math.Clamp(Math.Abs(strokeWidth) * 0.35, 0.75, 2.5);

    /// <summary>
    /// True when <paramref name="candidate"/> is far enough from the last
    /// kept point to be worth keeping. Sub-threshold jitter is invisible
    /// under the stroke width but costs a geometry segment per move.
    /// </summary>
    internal static bool ShouldAcceptPenPoint(Point last, Point candidate, double minDistance)
    {
        double dx = candidate.X - last.X;
        double dy = candidate.Y - last.Y;
        double threshold = Math.Max(0, minDistance);
        return (dx * dx) + (dy * dy) >= threshold * threshold;
    }

    /// <summary>
    /// Halves a point list in place, keeping the first and last points so
    /// the stroke's extent and current endpoint survive. Returns the new
    /// count. No-op below 3 points.
    /// </summary>
    internal static int DecimatePenPoints(List<Point> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count < 3)
        {
            return points.Count;
        }

        int write = 1;
        for (int read = 2; read < points.Count; read += 2)
        {
            points[write++] = points[read];
        }

        // Preserve the exact endpoint even when parity dropped it.
        if (write == 0 || points[write - 1] != points[points.Count - 1])
        {
            points[write++] = points[points.Count - 1];
        }

        points.RemoveRange(write, points.Count - write);
        return points.Count;
    }

    // Committed pen geometries, keyed by annotation instance (reference
    // identity): annotations are immutable, so the geometry never goes
    // stale, and entries die with the annotation. Without this, every
    // render pass (each mouse move of any later drag) rebuilt the whole
    // polyline geometry for every pen stroke on the canvas. The live
    // preview is excluded — its point list is still mutating.
    private readonly ConditionalWeakTable<PenAnnotation, StreamGeometry> _penGeometryCache = new();

    // Live-stroke prefix cache: rebuilding the whole polyline geometry on
    // every mouse move makes a long stroke O(n^2). The frozen prefix covers
    // all but the last LivePenTailPoints points and only grows (in chunks)
    // as points append; each frame then builds just the short tail. The
    // tail starts at the prefix's last point so the joint has no gap, and
    // the round line caps/joins hide the overlap. Invalidated when a new
    // stroke starts or decimation rewrites the point list.
    private const int LivePenTailPoints = 64;
    private StreamGeometry? _livePenPrefixGeometry;
    private int _livePenPrefixCount;

    private void DrawPen(DrawingContext dc, PenAnnotation pen)
    {
        var strokePen = GetAnnotationPen(pen);
        if (!ReferenceEquals(pen, _livePenPreview))
        {
            dc.DrawGeometry(
                null,
                strokePen,
                _penGeometryCache.GetValue(pen, static p => CreatePolyline(p.Points, false)));
            return;
        }

        var points = pen.Points;
        if (points.Count <= LivePenTailPoints * 2)
        {
            dc.DrawGeometry(null, strokePen, CreatePolyline(points, false));
            return;
        }

        int prefixTarget = points.Count - LivePenTailPoints;
        if (_livePenPrefixGeometry == null || _livePenPrefixCount > prefixTarget)
        {
            _livePenPrefixGeometry = CreatePolyline(points, 0, prefixTarget, false);
            _livePenPrefixCount = prefixTarget;
        }
        else if (prefixTarget - _livePenPrefixCount >= LivePenTailPoints)
        {
            _livePenPrefixGeometry = CreatePolyline(points, 0, prefixTarget, false);
            _livePenPrefixCount = prefixTarget;
        }

        dc.DrawGeometry(null, strokePen, _livePenPrefixGeometry);
        dc.DrawGeometry(
            null,
            strokePen,
            CreatePolyline(points, _livePenPrefixCount - 1, points.Count - _livePenPrefixCount + 1, false));
    }

    private void InvalidateLivePenPrefix()
    {
        _livePenPrefixGeometry = null;
        _livePenPrefixCount = 0;
    }

    private static StreamGeometry CreatePolyline(IReadOnlyList<Point> points, bool isFilled)
        => CreatePolyline(points, 0, points.Count, isFilled);

    private static StreamGeometry CreatePolyline(IReadOnlyList<Point> points, int start, int count, bool isFilled)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(points[start], isFilled, false);
            for (int i = start + 1; i < start + count; i++)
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
        // Same round-cap pen as every other annotation: reuse the shared
        // frozen instance instead of allocating per render. DrawLine
        // renders the shaft identically to a two-point polyline geometry.
        var pen = GetAnnotationPen(a);
        dc.DrawLine(pen, a.Start, a.End);

        if (!_arrowHeadCache.TryGetValue(a, out var head))
        {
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
            head = CreatePolyline([p1, a.End, p2], true);
            _arrowHeadCache.Add(a, head);
        }

        dc.DrawGeometry(GetFrozenBrush(a.Stroke), pen, head);
    }

    private void DrawStep(DrawingContext dc, StepAnnotation step, double pixelsPerDip)
    {
        dc.DrawEllipse(GetFrozenBrush(step.Stroke), null, step.Center, step.Radius, step.Radius);
        var ft = GetStepLayout(step, pixelsPerDip);
        var origin = new Point(
            step.Center.X - (ft.Width / 2),
            step.Center.Y - (ft.Height / 2));
        dc.DrawText(ft, origin);
    }

    /// <summary>A cached mosaic render plus the sampling inputs that can vary per render pass.</summary>
    private readonly record struct CachedMosaic(
        WriteableBitmap Source,
        int OriginX,
        int OriginY,
        int BlockSize,
        MosaicEffectKind Effect,
        WriteableBitmap Bitmap);

    /// <summary>A cached <see cref="FormattedText"/> plus the inputs that can vary per render pass.</summary>
    private readonly record struct CachedTextLayout(
        double PixelsPerDip,
        CultureInfo Culture,
        FormattedText Text);

    private FormattedText GetTextLayout(TextAnnotation t, double pixelsPerDip)
    {
        var culture = CultureInfo.CurrentCulture;
        if (_textLayoutCache.TryGetValue(t, out var box)
            && box.Value.PixelsPerDip.Equals(pixelsPerDip)
            && box.Value.Culture.Equals(culture))
        {
            return box.Value.Text;
        }

        var ft = new FormattedText(
            t.Text,
            culture,
            FlowDirection.LeftToRight,
            TextTypeface,
            t.FontSize,
            GetAnnotationBrush(t),
            pixelsPerDip);
        var layout = new CachedTextLayout(pixelsPerDip, culture, ft);
        if (box == null)
        {
            _textLayoutCache.Add(t, new StrongBox<CachedTextLayout>(layout));
        }
        else
        {
            box.Value = layout;
        }

        return ft;
    }

    private FormattedText GetStepLayout(StepAnnotation step, double pixelsPerDip)
    {
        var culture = CultureInfo.CurrentCulture;
        if (_stepLayoutCache.TryGetValue(step, out var box)
            && box.Value.PixelsPerDip.Equals(pixelsPerDip)
            && box.Value.Culture.Equals(culture))
        {
            return box.Value.Text;
        }

        var ft = new FormattedText(
            step.Number.ToString(CultureInfo.InvariantCulture),
            culture,
            FlowDirection.LeftToRight,
            TextTypeface,
            Math.Max(10, step.Radius),
            Brushes.White,
            pixelsPerDip);
        var layout = new CachedTextLayout(pixelsPerDip, culture, ft);
        if (box == null)
        {
            _stepLayoutCache.Add(step, new StrongBox<CachedTextLayout>(layout));
        }
        else
        {
            box.Value = layout;
        }

        return ft;
    }
}
