// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Image-first translate window: shows the original screenshot with a lightweight
/// processing animation, then swaps to the finished translated bitmap. OCR line
/// editors stay collapsed under an optional “adjust translations” expander.
/// </summary>
public sealed partial class TranslateResultWindow : Window, IDisposable
{
    private static readonly Color Accent = Color.FromRgb(72, 210, 110);
    private static readonly SolidColorBrush SuccessBrush = CreateFrozenBrush(48, 175, 85);
    private static readonly SolidColorBrush ErrorBrush = CreateFrozenBrush(214, 48, 49);
    private static readonly SolidColorBrush MutedStatusBrush = CreateFrozenBrush(100, 100, 108);
    private static readonly SolidColorBrush WarningBrush = CreateFrozenBrush(180, 120, 40);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly byte[]? _png;
    private readonly BitmapSource _originalImage;
    private readonly SnipSettings _settings;
    private readonly Image _imageView;
    private readonly ScrollViewer _imageScroll;
    private readonly Border _imageHost;
    private readonly Grid _imageStage;
    private readonly Border _dimLayer;
    private readonly Border _overlay;
    private readonly Border _busyBadge;
    private readonly ProgressBar _progress;
    private readonly TextBlock _overlayText;
    private readonly Button _cancelBusyButton;
    private readonly Rectangle _scanLine;
    private readonly Rectangle _shimmer;
    private readonly TranslateTransform _scanTransform;
    private readonly TranslateTransform _shimmerTransform;
    private readonly Expander _editExpander;
    private readonly StackPanel _linesPanel;
    private readonly ScrollViewer _linesScroll;
    private readonly TextBlock _status;
    private readonly Button _copyAllButton;
    private readonly Button _copySourceButton;
    private readonly Button _copyBilingualButton;
    private readonly Button _pinImageButton;
    private readonly Button _copyImageButton;
    private readonly Button _reapplyButton;
    private readonly Button _saveImageButton;
    private readonly FluentSettingsTheme _theme = FluentSettingsTheme.Detect();
    private readonly List<TextBox> _translationBoxes = new();
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private Storyboard? _busyStoryboard;
    private IReadOnlyList<string> _translations = [];
    private bool _busyAnimating;
    private bool _closed;
    private bool _disposed;
    private bool _actionBusy;
    private bool _zoomFitMode = true;
    private double _zoomFactor = 1.0;
    private bool _panning;
    private Point _panStart;
    private double _panStartH;
    private double _panStartV;
    private IReadOnlyList<OcrTextLine> _lines = [];

    public TranslateResultWindow(BitmapSource image, byte[]? png, SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(settings);

        // Freeze so ImageTranslateRenderer.Render can safely run via Task.Run.
        if (image.IsFrozen)
        {
            _originalImage = image;
        }
        else
        {
            var clone = image.Clone();
            clone.Freeze();
            _originalImage = clone;
        }

        _png = png;
        _settings = settings.Clone();

        Title = Properties.Resources.tr_window_title;
        var workArea = SystemParameters.WorkArea;
        double maxW = Math.Max(640, workArea.Width * 0.88);
        double maxH = Math.Max(440, workArea.Height * 0.88);
        Width = Math.Clamp(_originalImage.PixelWidth + 48, 640, maxW);
        Height = Math.Clamp(_originalImage.PixelHeight + 130, 440, maxH);
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 14;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        _theme.ApplyWindowChrome(this);

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        _imageView = new Image
        {
            Source = image,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72,
        };
        RenderOptions.SetBitmapScalingMode(_imageView, BitmapScalingMode.HighQuality);

        _imageScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            Content = _imageView,
        };
        _imageScroll.PreviewMouseWheel += OnImageMouseWheel;
        _imageScroll.PreviewMouseLeftButtonDown += OnImageMouseDown;
        _imageScroll.PreviewMouseMove += OnImageMouseMove;
        _imageScroll.PreviewMouseLeftButtonUp += OnImageMouseUp;

        _imageStage = new Grid { ClipToBounds = true };
        _imageStage.Children.Add(_imageScroll);

        // Soft dim while processing (kept under the scan/shimmer layers).
        _dimLayer = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(70, 20, 24, 32)),
            IsHitTestVisible = false,
        };
        _imageStage.Children.Add(_dimLayer);

        _scanTransform = new TranslateTransform();
        _scanLine = new Rectangle
        {
            Height = 2,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Fill = new LinearGradientBrush(
                Color.FromArgb(0, 72, 210, 110),
                Color.FromArgb(220, 72, 210, 110),
                new Point(0, 0.5),
                new Point(1, 0.5)),
            Opacity = 0.9,
            IsHitTestVisible = false,
            RenderTransform = _scanTransform,
            Visibility = Visibility.Collapsed,
        };
        _imageStage.Children.Add(_scanLine);

        _shimmerTransform = new TranslateTransform { X = -120 };
        _shimmer = new Rectangle
        {
            Width = 110,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Opacity = 0.35,
            Visibility = Visibility.Collapsed,
            RenderTransform = _shimmerTransform,
            Fill = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(90, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
                },
            },
        };
        _imageStage.Children.Add(_shimmer);

        _progress = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 3,
            Width = 140,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(Accent),
        };
        _overlayText = new TextBlock
        {
            Text = Properties.Resources.tr_busy,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Foreground = Brushes.White,
            FontSize = 13,
            MaxWidth = 280,
        };
        var badgeContent = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        badgeContent.Children.Add(_progress);
        badgeContent.Children.Add(_overlayText);
        _cancelBusyButton = _theme.CreateSecondaryButton(Properties.Resources.tr_cancel_busy);
        _cancelBusyButton.MinWidth = 88;
        _cancelBusyButton.Height = 28;
        _cancelBusyButton.Margin = new Thickness(0, 10, 0, 0);
        _cancelBusyButton.HorizontalAlignment = HorizontalAlignment.Center;
        _cancelBusyButton.Padding = new Thickness(12, 0, 12, 0);
        _cancelBusyButton.Click += (sender, e) =>
        {
            try
            {
                if (!_cts.IsCancellationRequested)
                {
                    _cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }

            Close();
        };
        badgeContent.Children.Add(_cancelBusyButton);
        _busyBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(210, 28, 32, 40)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 14, 18, 14),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeContent,
        };

        // Full-stage overlay hosts the status badge (and error messages).
        _overlay = new Border
        {
            Background = Brushes.Transparent,
            Child = _busyBadge,
        };
        _imageStage.Children.Add(_overlay);

        _imageHost = new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = _imageStage,
        };
        Grid.SetRow(_imageHost, 0);
        root.Children.Add(_imageHost);

        _linesPanel = new StackPanel();
        _linesScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _linesPanel,
            MaxHeight = 180,
        };
        _editExpander = new Expander
        {
            Header = Properties.Resources.tr_edit_translations,
            Foreground = _theme.TextPrimary,
            IsExpanded = false,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0),
            Content = _linesScroll,
        };
        Grid.SetRow(_editExpander, 1);
        root.Children.Add(_editExpander);

        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };
        Grid.SetRow(bottom, 2);
        root.Children.Add(bottom);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);

        _reapplyButton = CreateButton(Properties.Resources.tr_reapply, isDefault: false);
        _reapplyButton.Click += (sender, e) => SafeFireAndForget.Run(() => ReapplyAsync(), "TranslateResultWindow.ReapplyAsync", typeof(TranslateResultWindow));
        buttons.Children.Add(_reapplyButton);

        _pinImageButton = CreateButton(Properties.Resources.tr_pin_image, isDefault: false);
        _pinImageButton.Click += (sender, e) => PinTranslatedImage();
        buttons.Children.Add(_pinImageButton);

        _saveImageButton = CreateButton(Properties.Resources.tr_save_image, isDefault: false);
        _saveImageButton.Click += (sender, e) => SafeFireAndForget.Run(() => SaveImageAsync(), "TranslateResultWindow.SaveImageAsync", typeof(TranslateResultWindow));
        buttons.Children.Add(_saveImageButton);

        _copyImageButton = CreateButton(Properties.Resources.tr_copy_image, isDefault: true);
        _copyImageButton.Click += (sender, e) => SafeFireAndForget.Run(() => CopyImageAsync(), "TranslateResultWindow.CopyImageAsync", typeof(TranslateResultWindow));
        buttons.Children.Add(_copyImageButton);

        _copySourceButton = CreateButton(Properties.Resources.tr_copy_source, isDefault: false);
        _copySourceButton.Click += (sender, e) => CopyText(JoinSources());
        buttons.Children.Add(_copySourceButton);

        _copyBilingualButton = CreateButton(Properties.Resources.tr_copy_bilingual, isDefault: false);
        _copyBilingualButton.Click += (sender, e) => CopyText(JoinBilingual());
        buttons.Children.Add(_copyBilingualButton);

        _copyAllButton = CreateButton(Properties.Resources.tr_copy_all, isDefault: false);
        _copyAllButton.Click += (sender, e) => CopyText(JoinTranslations());
        buttons.Children.Add(_copyAllButton);

        var closeButton = CreateButton(Properties.Resources.ocr_close, isDefault: false);
        closeButton.IsCancel = true;
        closeButton.Click += (sender, e) => Close();
        buttons.Children.Add(closeButton);

        _status = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _theme.TextSecondary,
        };
        bottom.Children.Add(_status);

        UpdateActionButtons(enabled: false);

        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (sender, e) => SafeFireAndForget.Run(
            async () =>
            {
                StartBusyAnimation();
                await RunPipelineAsync().ConfigureAwait(true);
            },
            "TranslateResultWindow.RunPipelineAsync",
            typeof(TranslateResultWindow));
        Closed += OnClosed;
        SizeChanged += OnWindowSizeChanged;
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_busyAnimating)
        {
            StartBusyAnimation();
        }
    }

    private Button CreateButton(string text, bool isDefault)
    {
        var btn = isDefault ? _theme.CreatePrimaryButton(text) : _theme.CreateSecondaryButton(text);
        btn.MinWidth = 84;
        btn.Height = 30;
        btn.Margin = new Thickness(8, 0, 0, 0);
        btn.Padding = new Thickness(12, 0, 12, 0);
        btn.IsDefault = isDefault;
        return btn;
    }

    private async Task RunPipelineAsync()
    {
        var token = _cts.Token;
        SetBusy(OcrService.IsBusy
            ? Properties.Resources.tr_busy_ocr_wait
            : Properties.Resources.tr_busy_ocr);
        ITranslator? translator = null;
        FirefoxNmtTranslator? firefoxNmt = null;
        try
        {
            // Create the translator before OCR so the in-process Firefox NMT model can
            // start loading while recognition runs. Configuration was validated
            // by SnipWindow before this window opened.
            translator = TranslatorFactory.Create(_settings);

            firefoxNmt = translator as FirefoxNmtTranslator;
            if (firefoxNmt != null && _settings.PrewarmTranslatorOnTranslate)
            {
                SafeFireAndForget.Run(() => firefoxNmt.PrewarmAsync(_settings.TargetLanguage ?? "简体中文"), "TranslateResultWindow.PrewarmAsync", typeof(TranslateResultWindow));
            }

            // OCR returns fragments for inline code / punctuation runs; translating each
            // in place paints stray 1–2 character glyphs ("black dots"). Merge to one box
            // per visual line before translating and erasing.
            // PaddleOCR consumes the bitmap directly: png is null on that path so the
            // full-frame PNG encode/decode round trip is skipped entirely.
            var recognized = await OcrService.RecognizeForTranslateAsync(
                _originalImage,
                _png,
                _settings,
                token);
            _lines = TranslateLineMerger.Merge(recognized);
            if (_closed)
            {
                return;
            }

            if (_lines.Count == 0)
            {
                ShowMessage(Properties.Resources.ocr_no_text, isError: false);
                return;
            }

            SetBusy(Properties.Resources.tr_busy_translate);
            if (firefoxNmt != null)
            {
                firefoxNmt.ModelLoading += OnModelLoading;
                if (firefoxNmt.IsBusy)
                {
                    SetBusy(Properties.Resources.tr_busy_hymt_wait);
                }
            }

            var sources = _lines.Select(l => l.Text).ToList();
            var translateProgress = new Progress<TranslatorProgress>(p =>
                SetBusy(Properties.Resources.tr_busy_translate_progress
                    .Replace("{0}", p.Completed.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)
                    .Replace("{1}", p.Total.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)));

            // The translator loads its model and runs inference synchronously on the calling
            // thread; on the UI dispatcher that froze the busy animation and the progress
            // bar for the whole model load / generation. Progress<T> still marshals back.
            string? warningText = null;
            var translations = await Task.Run(
                () => TranslationPipeline.TranslateAsync(
                    translator,
                    _settings,
                    sources,
                    translateProgress,
                    onPartialFallback: (failed, total) =>
                        warningText = TranslatorBatch.FormatPartialFallback(failed, total),
                    cancellationToken: token),
                token);
            if (_closed)
            {
                return;
            }

            SetBusy(Properties.Resources.tr_busy_render);
            var lines = _lines;
            var rendered = await Task.Run(
                () => ImageTranslateRenderer.Render(_originalImage, lines, translations, token),
                token);
            if (_closed)
            {
                return;
            }

            _translations = translations?.ToList() ?? [];

            // Keep editors built but collapsed; shown only when the user expands Edit translations.
            BuildTranslationEditors(_lines, _translations);
            await ShowFinishedImageAsync(rendered);
            UpdateActionButtons(enabled: true);
            _status.Foreground = string.IsNullOrEmpty(warningText) ? MutedStatusBrush : WarningBrush;
            _status.Text = string.IsNullOrEmpty(warningText)
                ? Properties.Resources.tr_status_done
                    .Replace("{0}", _lines.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)
                    .Replace("{1}", _settings.TargetLanguage ?? string.Empty, StringComparison.Ordinal)
                : warningText;
        }
        catch (OperationCanceledException)
        {
            // Closed while OCR / translate / render was in flight.
        }
        catch (ObjectDisposedException)
        {
        }
        catch (OcrException ex)
        {
            if (!_closed)
            {
                ShowMessage(ex.Message, isError: true);
            }
        }
        catch (TranslatorException ex)
        {
            if (!_closed)
            {
                ShowMessage(ex.Message, isError: true);
            }
        }
        catch (Exception ex)
        {
            if (_closed)
            {
                return;
            }

            Log.Exception($"Snip image translate failed: {ex.Message}", ex, GetType());
            ShowMessage($"{Properties.Resources.tr_err_failed} {ex.Message}", isError: true);
        }
        finally
        {
            if (firefoxNmt != null)
            {
                firefoxNmt.ModelLoading -= OnModelLoading;
            }

            // FirefoxNmt is process-cached; only dispose short-lived translators.
            if (translator is not FirefoxNmtTranslator && translator is IDisposable d)
            {
                d.Dispose();
            }
        }
    }

    private async Task ShowFinishedImageAsync(BitmapSource rendered)
    {
        StopBusyAnimation();
        Cursor = null;
        _overlay.Visibility = Visibility.Collapsed;
        _editExpander.Visibility = Visibility.Visible;
        _editExpander.IsExpanded = false;

        // Brief crossfade: fade out original → swap → fade in result.
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fadeOut.Completed += (sender, e) => tcs.TrySetResult();
        _imageView.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        await tcs.Task.ConfigureAwait(true);
        if (_closed)
        {
            return;
        }

        _imageView.Source = rendered;
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        _imageView.BeginAnimation(UIElement.OpacityProperty, fadeIn);
    }

    private void BuildTranslationEditors(IReadOnlyList<OcrTextLine> lines, IReadOnlyList<string> translations)
    {
        _linesPanel.Children.Clear();
        _translationBoxes.Clear();

        for (int i = 0; i < lines.Count; i++)
        {
            var card = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 220, 224)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 8),
                Background = Brushes.White,
            };

            var stack = new StackPanel();

            // Source OCR stays subtle and secondary - not the primary UI.
            stack.Children.Add(new TextBlock
            {
                Text = lines[i].Text,
                Foreground = new SolidColorBrush(Color.FromRgb(150, 150, 156)),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4),
            });

            var box = CreateTranslationBox(i < translations.Count ? translations[i] : null);
            try
            {
                stack.Children.Add(box);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("different thread", StringComparison.OrdinalIgnoreCase))
            {
                // PowerToys Run's application-level TextBox style can be owned by the
                // host UI thread, so applying it here throws VerifyAccess. A local empty
                // style keeps this box off the implicit style path.
                Log.Exception($"Snip translate editor style fallback: {ex.Message}", ex, GetType());
                box = CreateTranslationBox(i < translations.Count ? translations[i] : null, withLocalStyle: true);
                stack.Children.Add(box);
            }

            _translationBoxes.Add(box);

            card.Child = stack;
            _linesPanel.Children.Add(card);
        }
    }

    private static TextBox CreateTranslationBox(string? translation, bool withLocalStyle = false)
    {
        var box = new TextBox
        {
            Text = translation ?? string.Empty,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 28,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
        };
        if (withLocalStyle)
        {
            box.Style = new Style(typeof(TextBox));
        }

        ClipboardService.AttachExcludedCopy(box);
        return box;
    }

    private string JoinTranslations()
        => string.Join(Environment.NewLine, CollectTranslations());

    private string JoinSources()
        => string.Join(Environment.NewLine, _lines.Select(l => l.Text ?? string.Empty));

    private string JoinBilingual()
        => TranslatorBatch.FormatBilingualText(
            _lines.Select(l => l.Text ?? string.Empty).ToList(),
            CollectTranslations());

    private void PinTranslatedImage()
    {
        if (_closed || _actionBusy || _imageView.Source is not BitmapSource bmp)
        {
            return;
        }

        // Synchronous window construction on the UI thread: a failure here
        // (bitmap copy in the PinImageWindow ctor, HWND creation in Show)
        // must not escape the Click handler as an unhandled Dispatcher
        // exception in the host.
        PinImageWindow? pinWindow = null;
        try
        {
            pinWindow = new PinImageWindow(bmp, _settings);
            pinWindow.Show();
            pinWindow.Activate();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip translate pin image failed: {ex.Message}", ex, GetType());
            try
            {
                pinWindow?.Close();
            }
            catch
            {
                // Already failing to pin; a half-shown window that also
                // refuses to close must not mask the original failure.
            }

            if (!_closed)
            {
                _status.Foreground = ErrorBrush;
                _status.Text = $"{Properties.Resources.msg_failed} {ex.Message}";
            }
        }
    }

    private void OnModelLoading(object? sender, EventArgs e)
    {
        // Never block the loader thread with Dispatcher.Invoke (UI may be awaiting TranslateAsync).
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_closed)
            {
                SetBusy(Properties.Resources.tr_busy_loading_model);
            }
        }));
    }

    private void SetBusy(string message)
    {
        if (_closed)
        {
            return;
        }

        _overlay.Visibility = Visibility.Visible;
        _busyBadge.Visibility = Visibility.Visible;
        _progress.Visibility = Visibility.Visible;
        _cancelBusyButton.Visibility = Visibility.Visible;
        _overlayText.Text = message;
        _overlayText.Foreground = Brushes.White;
        _editExpander.Visibility = Visibility.Collapsed;
        _editExpander.IsExpanded = false;
        Cursor = Cursors.AppStarting;
        UpdateActionButtons(enabled: false);
        StartBusyAnimation();
    }

    private void ShowMessage(string message, bool isError)
    {
        if (_closed)
        {
            return;
        }

        StopBusyAnimation();
        Cursor = null;
        _dimLayer.Visibility = Visibility.Visible;
        _progress.Visibility = Visibility.Collapsed;
        _cancelBusyButton.Visibility = Visibility.Visible;
        _cancelBusyButton.Content = Properties.Resources.ocr_close;
        _overlay.Visibility = Visibility.Visible;
        _busyBadge.Visibility = Visibility.Visible;
        _overlayText.Text = message;
        _overlayText.Foreground = isError ? ErrorBrush : Brushes.White;
        _editExpander.Visibility = Visibility.Collapsed;
        _imageView.BeginAnimation(UIElement.OpacityProperty, null);
        _imageView.Opacity = 0.55;
        UpdateActionButtons(enabled: false);
    }

    private void UpdateActionButtons(bool enabled)
    {
        if (_copyAllButton == null || _copyImageButton == null
            || _reapplyButton == null || _saveImageButton == null
            || _copySourceButton == null || _copyBilingualButton == null
            || _pinImageButton == null)
        {
            return;
        }

        _reapplyButton.IsEnabled = enabled;
        _pinImageButton.IsEnabled = enabled;
        _saveImageButton.IsEnabled = enabled;
        _copySourceButton.IsEnabled = enabled;
        _copyBilingualButton.IsEnabled = enabled;
        _copyAllButton.IsEnabled = enabled;
        _copyImageButton.IsEnabled = enabled;
    }

    private async Task ReapplyAsync()
    {
        if (_closed || _actionBusy || _lines.Count == 0)
        {
            return;
        }

        var translations = CollectTranslations();
        if (translations.Count != _lines.Count)
        {
            return;
        }

        _actionBusy = true;
        UpdateActionButtons(enabled: false);
        Cursor = Cursors.AppStarting;
        _status.Foreground = MutedStatusBrush;
        _status.Text = Properties.Resources.tr_busy_rerender;

        try
        {
            var token = _cts.Token;
            var rendered = await Task.Run(() => ImageTranslateRenderer.Render(_originalImage, _lines, translations, token), token);
            if (_closed)
            {
                return;
            }

            _translations = translations;
            _imageView.BeginAnimation(UIElement.OpacityProperty, null);
            _imageView.Opacity = 1;
            _imageView.Source = rendered;
            _status.Foreground = SuccessBrush;
            _status.Text = Properties.Resources.tr_status_reapplied;
            UpdateActionButtons(enabled: true);
            Cursor = null;
        }
        catch (OperationCanceledException)
        {
            // The window closed while rendering.
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip translate re-apply failed: {ex.Message}", ex, GetType());
            if (!_closed)
            {
                Cursor = null;
                _status.Foreground = ErrorBrush;
                _status.Text = $"{Properties.Resources.tr_err_rerender} {ex.Message}";
                UpdateActionButtons(enabled: true);
            }
        }
        finally
        {
            _actionBusy = false;
        }
    }

    private async Task SaveImageAsync()
    {
        if (_closed || _actionBusy || _imageView.Source is not BitmapSource bmp)
        {
            return;
        }

        _actionBusy = true;
        UpdateActionButtons(enabled: false);
        try
        {
            var initialDir = ScreenshotFileSaver.ResolveDirectory(
                _settings.SaveDirectory, SnipSettings.DefaultSaveFolder);
            try
            {
                if (!string.IsNullOrWhiteSpace(initialDir) && !Directory.Exists(initialDir))
                {
                    Directory.CreateDirectory(initialDir);
                }
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip translate save dir create failed: {ex.Message}", ex, GetType());
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Properties.Resources.tr_save_dialog_title,
                DefaultExt = PngEncoder.ExtensionFor(_settings.DefaultSaveFormat),
                FileName = string.IsNullOrWhiteSpace(_settings.FileNameTemplate)
                    ? ScreenshotFileSaver.BuildTranslatedFileName(
                        PngEncoder.ExtensionFor(_settings.DefaultSaveFormat))
                    : ScreenshotFileSaver.BuildFileName(
                        _settings.FileNameTemplate,
                        bmp.PixelWidth,
                        bmp.PixelHeight,
                        PngEncoder.ExtensionFor(_settings.DefaultSaveFormat)),
                Filter = Properties.Resources.save_dialog_filter,
                FilterIndex = PngEncoder.SaveDialogFilterIndex(_settings.DefaultSaveFormat),
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
            {
                dialog.InitialDirectory = initialDir;
            }

            if (dialog.ShowDialog(this) != true)
            {
                UpdateActionButtons(enabled: true);
                return;
            }

            // Freeze on UI, encode straight to the file (no Encode→byte[]→WriteAllBytes).
            await PngEncoder.EncodeToFileAsync(
                bmp,
                dialog.FileName,
                PngEncoder.FormatFromPath(dialog.FileName),
                _settings.JpegQuality);
            if (_closed)
            {
                return;
            }

            ScreenshotFileSaver.MaybeOpenFolderAfterSave(_settings, dialog.FileName);
            _status.Foreground = SuccessBrush;
            _status.Text = $"{Properties.Resources.tr_image_saved} {dialog.FileName}";
            UpdateActionButtons(enabled: true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip translate save image failed: {ex.Message}", ex, GetType());
            if (!_closed)
            {
                _status.Foreground = ErrorBrush;
                _status.Text = $"{Properties.Resources.tr_err_save_image} {ex.Message}";
                UpdateActionButtons(enabled: true);
            }
        }
        finally
        {
            _actionBusy = false;
        }
    }

    private IReadOnlyList<string> CollectTranslations()
    {
        if (_translationBoxes.Count == _lines.Count && _translationBoxes.Count > 0)
        {
            return _translationBoxes.Select(b => b.Text ?? string.Empty).ToList();
        }

        return _translations.ToList();
    }

    private void CopyText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            ClipboardService.CopyText(text);
            _status.Foreground = SuccessBrush;
            _status.Text = Properties.Resources.ocr_copied;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            Log.Exception($"Snip translate clipboard copy failed: {ex.Message}", ex, GetType());
            _status.Foreground = ErrorBrush;
            _status.Text = Properties.Resources.ocr_copy_failed;
        }
    }

    private async Task CopyImageAsync()
    {
        if (_closed || _actionBusy || _imageView.Source is not BitmapSource bmp)
        {
            return;
        }

        _actionBusy = true;
        UpdateActionButtons(enabled: false);
        try
        {
            // Large frames: CopyPixels + PNG encode off UI (ClipboardService.CopyBitmapAsync).
            bool copied = await ClipboardService.CopyBitmapAsync(bmp).ConfigureAwait(true);
            if (_closed)
            {
                return;
            }

            _status.Foreground = copied ? SuccessBrush : ErrorBrush;
            _status.Text = copied
                ? Properties.Resources.tr_image_copied
                : Properties.Resources.ocr_copy_failed;
            UpdateActionButtons(enabled: true);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip translate image copy failed: {ex.Message}", ex, GetType());
            if (!_closed)
            {
                _status.Foreground = ErrorBrush;
                _status.Text = Properties.Resources.ocr_copy_failed;
                UpdateActionButtons(enabled: true);
            }
        }
        finally
        {
            _actionBusy = false;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopBusyAnimation();
        try
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
        }

        _cts.Dispose();
        GC.SuppressFinalize(this);
    }
}
