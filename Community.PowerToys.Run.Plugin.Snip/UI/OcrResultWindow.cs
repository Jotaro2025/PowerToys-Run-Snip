// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// "Extract text" window: the captured region on the left, the
/// recognized (editable, selectable) text on the right, plus copy actions.
/// Runs the OCR when it opens and shows a busy state until the text arrives.
/// </summary>
public sealed class OcrResultWindow : Window, IDisposable
{
    private readonly FluentSettingsTheme _theme = FluentSettingsTheme.Detect();
    private readonly BitmapSource _image;
    private readonly byte[]? _png;
    private readonly Border _qrBanner;
    private readonly TextBlock _qrPayloadText;
    private readonly Button _qrCopyButton;
    private readonly Button _qrOpenUrlButton;
    private readonly TextBox _textBox;
    private readonly Border _overlay;
    private readonly ProgressBar _progress;
    private readonly TextBlock _overlayText;
    private readonly TextBlock _status;
    private readonly Button _copyButton;
    private readonly Button _exportButton;
    private readonly Button _copyAllButton;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly SnipSettings _settings;
    private Uri? _detectedHttpUri;
    private string? _detectedCodeText;
    private bool _closed;
    private System.Collections.Generic.IReadOnlyList<OcrTextLine>? _lines;
    private bool _disposed;
    private Task _recognitionTask = Task.CompletedTask;
    private System.Windows.Threading.DispatcherTimer? _statusClearTimer;

    public OcrResultWindow(BitmapSource image, byte[]? png, SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(image);

        // Store an independent frozen copy: Freezable.Freeze() cascades through
        // CroppedBitmap chains, so freezing the passed bitmap directly would also
        // freeze the editor's live WriteableBitmap source (whose next Lock() in the
        // pixel magnifier throws InvalidOperationException).
        _image = image.IsFrozen ? image : BitmapPreview.MaterializeFrozen(image);
        _png = png;
        _settings = settings?.Clone() ?? new SnipSettings();

        Title = Properties.Resources.ocr_window_title;
        Width = 760;
        Height = 460;
        MinWidth = 420;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        FontFamily = FluentSettingsTheme.BodyFont;
        FontSize = 14;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        _theme.ApplyWindowChrome(this);

        var root = new DockPanel { LastChildFill = true };
        Content = root;

        // Bottom: Fluent footer bar with status on the left and actions on the right.
        var bottom = new DockPanel { LastChildFill = true };
        var footer = new Border
        {
            Background = _theme.FooterBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 10),
            Child = bottom,
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var contentGrid = new Grid { Margin = new Thickness(14, 14, 14, 12) };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(contentGrid);

        // Left: the captured region, scaled down to fit (never up).
        var imageHost = new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = new Image
            {
                Source = _image,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        RenderOptions.SetBitmapScalingMode(imageHost.Child, BitmapScalingMode.HighQuality);
        Grid.SetColumn(imageHost, 0);
        contentGrid.Children.Add(imageHost);

        // Right: recognized QR/barcode banner (when detected) + recognized text, with a busy / error overlay on top.
        var textHost = new Grid();
        textHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        textHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(textHost, 2);
        contentGrid.Children.Add(textHost);

        _qrPayloadText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.SuccessText,
        };
        _qrCopyButton = CreateButton(Properties.Resources.qr_copy, isDefault: false);
        _qrCopyButton.MinWidth = 72;
        _qrCopyButton.Height = 26;
        _qrCopyButton.Click += (sender, e) => CopyText(_detectedCodeText);

        _qrOpenUrlButton = CreateButton(Properties.Resources.qr_open_url, isDefault: false);
        _qrOpenUrlButton.MinWidth = 72;
        _qrOpenUrlButton.Height = 26;
        _qrOpenUrlButton.Visibility = Visibility.Collapsed;
        _qrOpenUrlButton.Click += (sender, e) => OpenDetectedUrl();

        var qrDock = new DockPanel { LastChildFill = true };
        var qrButtons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(qrButtons, Dock.Right);
        qrButtons.Children.Add(_qrCopyButton);
        qrButtons.Children.Add(_qrOpenUrlButton);
        qrDock.Children.Add(qrButtons);
        qrDock.Children.Add(_qrPayloadText);

        _qrBanner = new Border
        {
            Background = _theme.IsDark
                ? new SolidColorBrush(Color.FromRgb(28, 46, 34))
                : new SolidColorBrush(Color.FromRgb(232, 248, 238)),
            BorderBrush = _theme.IsDark
                ? new SolidColorBrush(Color.FromRgb(56, 110, 74))
                : new SolidColorBrush(Color.FromRgb(160, 224, 182)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Child = qrDock,
        };
        Grid.SetRow(_qrBanner, 0);
        textHost.Children.Add(_qrBanner);

        _textBox = _theme.CreateTextBox();
        _textBox.AcceptsReturn = true;
        _textBox.AcceptsTab = true;
        _textBox.TextWrapping = TextWrapping.Wrap;
        _textBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _textBox.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _textBox.VerticalContentAlignment = VerticalAlignment.Top;
        _textBox.Padding = new Thickness(10, 8, 10, 8);
        _textBox.IsEnabled = false;
        ClipboardService.AttachExcludedCopy(_textBox);
        _textBox.SelectionChanged += (sender, e) => UpdateCopyButtons();
        _textBox.TextChanged += (sender, e) => UpdateCopyButtons();
        Grid.SetRow(_textBox, 1);
        textHost.Children.Add(_textBox);

        _progress = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 4,
            Width = 160,
            Margin = new Thickness(0, 0, 0, 10),
            Foreground = _theme.Accent,
        };
        _overlayText = new TextBlock
        {
            Text = Properties.Resources.ocr_busy,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Foreground = _theme.TextSecondary,
        };
        var overlayContent = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16),
        };
        overlayContent.Children.Add(_progress);
        overlayContent.Children.Add(_overlayText);
        var overlayColor = _theme.CardBg.Color;
        _overlay = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(238, overlayColor.R, overlayColor.G, overlayColor.B)),
            Child = overlayContent,
        };
        Grid.SetRow(_overlay, 1);
        textHost.Children.Add(_overlay);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);

        _copyButton = CreateButton(Properties.Resources.ocr_copy, isDefault: true);
        _copyButton.Click += (sender, e) => CopyText(_textBox.SelectionLength > 0 ? _textBox.SelectedText : _textBox.Text);
        buttons.Children.Add(_copyButton);

        _copyAllButton = CreateButton(Properties.Resources.ocr_copy_all, isDefault: false);
        _copyAllButton.Click += (sender, e) => CopyText(_textBox.Text);
        buttons.Children.Add(_copyAllButton);

        _exportButton = CreateButton(Properties.Resources.ocr_export, isDefault: false);
        _exportButton.Click += (sender, e) => ExportLines();
        buttons.Children.Add(_exportButton);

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

        UpdateCopyButtons();

        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (sender, e) =>
        {
            if (!_closed && !_disposed)
            {
                _recognitionTask = RecognizeAsync();
            }
        };
        Closed += OnClosed;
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

    private async Task RecognizeAsync()
    {
        SetBusy(OcrService.IsBusy
            ? Properties.Resources.ocr_busy_waiting
            : Properties.Resources.ocr_busy);

        // _image is an independent frozen copy from the constructor, so the
        // full-frame copy below is safe off the STA.
        // QR scanning and OCR are independent: run them concurrently instead of
        // making the OCR wait for a full-image barcode scan.
        var image = _image;
        var token = _cts.Token;

        // Shared-frame fast path: when no OCR upscale is needed, copy the
        // frame once into a pooled BGRA32 buffer and let both the QR scanner
        // and OCR read it (previously each copied the full frame, and the
        // PNG path decoded the PNG again inside OCR). Small images keep the
        // upscale path, which needs its own scaled bitmap.
        byte[]? sharedPixels = null;
        int sharedStride = 0;
        int sharedByteCount = 0;
        Task<System.Collections.Generic.IReadOnlyList<QrAndBarcodeScanner.ScanResult>> scanTask;
        Task<System.Collections.Generic.IReadOnlyList<OcrTextLine>> linesTask;
        if (!OcrUpscalePolicy.NeedsUpscale(image.PixelWidth, image.PixelHeight)
            && image.PixelWidth > 0 && image.PixelHeight > 0)
        {
            var bgra = image.Format == PixelFormats.Bgra32
                ? image
                : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            if (!bgra.IsFrozen && bgra.CanFreeze)
            {
                bgra.Freeze();
            }

            sharedStride = checked(bgra.PixelWidth * 4);
            sharedByteCount = checked(sharedStride * bgra.PixelHeight);
            sharedPixels = ArrayPool<byte>.Shared.Rent(sharedByteCount);
            bgra.CopyPixels(sharedPixels, sharedStride, 0);
            var shared = new ReadOnlyMemory<byte>(sharedPixels, 0, sharedByteCount);
            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            int stride = sharedStride;
            scanTask = Task.Run(
                () => ScanCodesSafely(shared, w, h, stride, token),
                token);
            linesTask = OcrService.RecognizeLinesAsync(shared, w, h, stride, _settings, token);
        }
        else
        {
            scanTask = Task.Run(
                () => ScanCodesSafely(image, token),
                token);
            linesTask = _png != null
                ? OcrService.RecognizeLinesAsync(_png, _settings, token)
                : OcrService.RecognizeLinesAsync(image, _settings, token);
        }

        try
        {
            await Task.WhenAll(scanTask, linesTask).ConfigureAwait(true);

            if (_closed)
            {
                return;
            }

            var scannedCodes = await scanTask.ConfigureAwait(true);
            ApplyDetectedCodes(scannedCodes);
            var lines = await linesTask.ConfigureAwait(true);
            var text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            if (_closed)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrEmpty(_detectedCodeText))
            {
                text = _detectedCodeText;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                ShowMessage(Properties.Resources.ocr_no_text, isError: false);
                return;
            }

            _lines = lines;
            Cursor = null;
            _textBox.Text = text;
            _textBox.IsEnabled = true;
            _overlay.Visibility = Visibility.Collapsed;
            UpdateCopyButtons();
            _textBox.Focus();
        }
        catch (OperationCanceledException)
        {
            // Window closed while OCR was running / queued.
        }
        catch (ObjectDisposedException)
        {
            // CTS or OCR resources disposed after close.
        }
        catch (OcrException ex)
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

            Log.Exception($"Snip text extraction failed: {ex.Message}", ex, GetType());
            ShowMessage(SimdPaddleOcrService.FailedMessage(ex.Message), isError: true);
        }
        finally
        {
            // Also observe the scanner if constructing the OCR task failed.
            try
            {
                await scanTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Already reported by WhenAll above, or the owner has closed.
            }

            // Both consumers are done (or cancelled) by now; the shared
            // buffer must not return to the pool while either still reads it.
            try
            {
                await linesTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Already reported above.
            }

            if (sharedPixels != null)
            {
                ArrayPool<byte>.Shared.Return(sharedPixels);
            }
        }
    }

    /// <summary>
    /// Runs QR/barcode scanning without letting unexpected decoder errors abort
    /// the concurrent OCR text recognition.
    /// </summary>
    internal static System.Collections.Generic.IReadOnlyList<QrAndBarcodeScanner.ScanResult> ScanCodesSafely(
        BitmapSource image,
        CancellationToken token,
        Func<BitmapSource, CancellationToken, System.Collections.Generic.IReadOnlyList<QrAndBarcodeScanner.ScanResult>>? scanner = null)
    {
        try
        {
            return (scanner ?? QrAndBarcodeScanner.Scan)(image, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip QR/barcode scan skipped: {ex.Message}", typeof(OcrResultWindow));
            return Array.Empty<QrAndBarcodeScanner.ScanResult>();
        }
    }

    private static System.Collections.Generic.IReadOnlyList<QrAndBarcodeScanner.ScanResult> ScanCodesSafely(
        ReadOnlyMemory<byte> bgra,
        int width,
        int height,
        int stride,
        CancellationToken token)
    {
        try
        {
            return QrAndBarcodeScanner.ScanBgra(bgra.Span, width, height, stride, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip QR/barcode scan skipped: {ex.Message}", typeof(OcrResultWindow));
            return Array.Empty<QrAndBarcodeScanner.ScanResult>();
        }
    }

    private void SetBusy(string message)
    {
        _overlay.Visibility = Visibility.Visible;
        _progress.Visibility = Visibility.Visible;
        _overlayText.Text = message;
        _overlayText.Foreground = _theme.TextSecondary;
        _textBox.IsEnabled = false;
        Cursor = Cursors.AppStarting;
    }

    private void ShowMessage(string message, bool isError)
    {
        if (_closed)
        {
            return;
        }

        Cursor = null;
        _progress.Visibility = Visibility.Collapsed;
        _overlay.Visibility = Visibility.Visible;
        _overlayText.Text = message;
        _overlayText.Foreground = isError ? _theme.ErrorText : _theme.TextSecondary;
        UpdateCopyButtons();
    }

    private void UpdateCopyButtons()
    {
        if (_copyButton == null || _copyAllButton == null)
        {
            return;
        }

        var hasText = _textBox.IsEnabled && !string.IsNullOrEmpty(_textBox.Text);
        _copyButton.IsEnabled = hasText;
        _copyAllButton.IsEnabled = hasText;
    }

    private void ApplyDetectedCodes(System.Collections.Generic.IReadOnlyList<QrAndBarcodeScanner.ScanResult> codes)
    {
        if (codes == null || codes.Count == 0)
        {
            _qrBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var first = codes[0];
        _detectedCodeText = first.Text;
        _detectedHttpUri = first.HttpUri;
        _qrPayloadText.Text = $"{Properties.Resources.qr_detected_prefix}[{first.Format}] {first.Text}";
        _qrPayloadText.ToolTip = first.Text;
        _qrOpenUrlButton.Visibility = _detectedHttpUri != null ? Visibility.Visible : Visibility.Collapsed;
        _qrBanner.Visibility = Visibility.Visible;
    }

    private void OpenDetectedUrl()
    {
        if (_detectedHttpUri == null)
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_detectedHttpUri.AbsoluteUri)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip QR open URL failed: {ex.Message}", ex, GetType());
        }
    }

    private void CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            ClipboardService.CopyText(text);
            ShowTransientStatus(Properties.Resources.ocr_copied, _theme.SuccessText.Color);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            Log.Exception($"Snip OCR clipboard copy failed: {ex.Message}", ex, GetType());
            ShowTransientStatus(Properties.Resources.ocr_copy_failed, _theme.ErrorText.Color);
        }
    }

    /// <summary>
    /// Shows a status message that clears after 2 seconds so a stale
    /// "Copied" does not linger next to later status hints.
    /// </summary>
    private void ShowTransientStatus(string message, Color color)
    {
        if (_statusClearTimer == null)
        {
            _statusClearTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            _statusClearTimer.Tick += StatusClearTimerTick;
        }

        _statusClearTimer.Stop();
        _status.Foreground = new SolidColorBrush(color);
        _status.Text = message;
        _statusClearTimer.Start();
    }

    private void StatusClearTimerTick(object? sender, EventArgs e)
    {
        _statusClearTimer?.Stop();
        _status.Text = string.Empty;
    }

    private void ExportLines()
    {
        if (_lines == null || _lines.Count == 0)
        {
            return;
        }

        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Properties.Resources.ocr_export,
                DefaultExt = ".md",
                Filter = Properties.Resources.ocr_export_filter,
                AddExtension = true,
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            var format = dialog.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? OcrExport.Format.Json
                : OcrExport.Format.Markdown;
            System.IO.File.WriteAllText(dialog.FileName, OcrExport.Render(_lines, format));
            ShowTransientStatus(
                $"{Properties.Resources.ocr_export_saved}: {System.IO.Path.GetFileName(dialog.FileName)}",
                _theme.SuccessText.Color);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip OCR export failed: {ex.Message}", ex, GetType());
            ShowTransientStatus(ex.Message, _theme.ErrorText.Color);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        // Ctrl+C copies the recognized text when the editable box has no
        // selection of its own; Ctrl+E opens the export dialog.
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && _textBox.SelectionLength == 0 && _copyButton.IsEnabled)
        {
            CopyText(_textBox.Text);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.E && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            ExportLines();
            e.Handled = true;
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
        _closed = true;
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

        SafeFireAndForget.Run(() => DisposeAfterRecognitionAsync(), "OcrResultWindow.DisposeAfterRecognitionAsync", typeof(OcrResultWindow));
        _statusClearTimer?.Stop();
        GC.SuppressFinalize(this);
    }

    private async Task DisposeAfterRecognitionAsync()
    {
        try
        {
            await _recognitionTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip OCR cleanup failed: {ex.Message}", ex, GetType());
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
