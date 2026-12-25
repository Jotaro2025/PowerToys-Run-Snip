// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

/// <summary>
/// Standalone text translation window powered by the local Firefox NMT engine.
/// </summary>
public sealed class TextTranslateWindow : Window
{
    private static readonly (string Code, string Label)[] Languages =
    [
        ("zh-Hans", "简体中文 (zh-Hans)"),
        ("zh-Hant", "繁體中文 (zh-Hant)"),
        ("en", "English (en)"),
        ("ja", "日本語 (ja)"),
        ("ko", "한국어 (ko)"),
        ("fr", "Français (fr)"),
        ("de", "Deutsch (de)"),
        ("es", "Español (es)"),
        ("ru", "Русский (ru)"),
        ("pt", "Português (pt)"),
        ("it", "Italiano (it)"),
        ("vi", "Tiếng Việt (vi)"),
        ("ar", "العربية (ar)"),
    ];

    // Snapshot handed in at construction; refreshed via UpdateSettings when
    // SnipController reuses this window, so it never reads the live
    // Main._settings while UpdateSettings rewrites it field-by-field.
    private readonly FluentSettingsTheme _theme = FluentSettingsTheme.Detect();
    private SnipSettings _settings;
    private ComboBox _sourceLang = null!;
    private ComboBox _targetLang = null!;
    private Button _swapBtn = null!;
    private Button _translateBtn = null!;
    private TextBox _sourceBox = null!;
    private TextBox _targetBox = null!;
    private TextBlock _charCount = null!;
    private TextBlock _statusText = null!;
    private CancellationTokenSource? _activeCts;

    public TextTranslateWindow(SnipSettings settings, string? initialText = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;

        Title = Properties.Resources.txt_tr_window_title;
        Width = 740;
        Height = 500;
        MinWidth = 540;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = FluentSettingsTheme.BodyFont;
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        _theme.ApplyWindowChrome(this);

        BuildUi();
        SelectInitialLanguages();

        if (!string.IsNullOrWhiteSpace(initialText))
        {
            _sourceBox.Text = initialText.Trim();
        }

        Loaded += OnLoaded;
        Closed += (_, _) => CancelActive();
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    /// <summary>
    /// Replaces the settings snapshot when this window is reused for a new
    /// invocation. Must be called on this window's dispatcher. Language combo
    /// selections are left as the user last set them in this window.
    /// </summary>
    internal void UpdateSettings(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    public void SetSourceAndTranslate(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _sourceBox.Text = text.Trim();
        StartTranslateCurrent();
    }

    private void StartTranslateCurrent()
    {
        SafeFireAndForget.Run(
            () => TranslateCurrentAsync(),
            "TextTranslateWindow.TranslateCurrentAsync",
            typeof(TextTranslateWindow));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _sourceBox.Focus();
        _sourceBox.CaretIndex = _sourceBox.Text.Length;

        if (_settings.PrewarmTranslatorOnTranslate && _settings.TranslatorProvider == TranslatorProvider.FirefoxNmt)
        {
            try
            {
                string target = SelectedTargetLang();
                var translator = FirefoxNmtTranslatorCache.GetOrCreate(
                    _settings.FirefoxNmtModelDir,
                    SelectedSourceLang(),
                    _settings.FirefoxNmtOfflineMode);
                SafeFireAndForget.Run(
                    () => translator.PrewarmAsync(target),
                    "TextTranslateWindow.PrewarmAsync",
                    typeof(TextTranslateWindow));
            }
            catch (Exception ex)
            {
                // Prewarm is best-effort; never fail the Loaded handler for it.
                Log.Warn($"TextTranslate prewarm failed: {ex.Message}", typeof(TextTranslateWindow));
            }
        }

        if (!string.IsNullOrWhiteSpace(_sourceBox.Text))
        {
            StartTranslateCurrent();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            StartTranslateCurrent();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void BuildUi()
    {
        var root = new DockPanel { LastChildFill = true };
        Content = root;

        // Bottom Fluent footer bar.
        var statusBar = new DockPanel();
        var footer = new Border
        {
            Background = _theme.FooterBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 10),
            Child = statusBar,
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new DockPanel { LastChildFill = true, Margin = new Thickness(14, 14, 14, 12) };
        root.Children.Add(body);

        // Top toolbar: Source lang <-> Target lang + Translate button.
        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(topBar, Dock.Top);

        _translateBtn = _theme.CreatePrimaryButton(Properties.Resources.txt_tr_btn_translate);
        _translateBtn.Click += (_, _) => StartTranslateCurrent();
        DockPanel.SetDock(_translateBtn, Dock.Right);
        topBar.Children.Add(_translateBtn);

        var langBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _sourceLang = CreateLangCombo(includeAuto: true);
        _swapBtn = _theme.CreateSecondaryButton("⇄");
        _swapBtn.MinWidth = 40;
        _swapBtn.Padding = new Thickness(10, 0, 10, 0);
        _swapBtn.Margin = new Thickness(8, 0, 8, 0);
        _swapBtn.ToolTip = Properties.Resources.txt_tr_btn_swap;
        _swapBtn.Click += (_, _) => SwapLanguages();

        _targetLang = CreateLangCombo(includeAuto: false);

        langBar.Children.Add(_sourceLang);
        langBar.Children.Add(_swapBtn);
        langBar.Children.Add(_targetLang);
        topBar.Children.Add(langBar);
        body.Children.Add(topBar);

        _charCount = new TextBlock
        {
            Foreground = _theme.TextSecondary,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(_charCount, Dock.Right);
        statusBar.Children.Add(_charCount);

        _statusText = new TextBlock
        {
            Text = Properties.Resources.txt_tr_hint_shortcut,
            Foreground = _theme.TextSecondary,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        statusBar.Children.Add(_statusText);

        // Main split grid: Source | Target.
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _sourceBox = CreateEditorBox(readOnly: false);
        _sourceBox.TextChanged += (_, _) => UpdateCharCount();
        var clearBtn = CreateSmallButton(Properties.Resources.txt_tr_btn_clear);
        clearBtn.Click += (_, _) =>
        {
            _sourceBox.Clear();
            _targetBox.Clear();
            _statusText.Text = Properties.Resources.txt_tr_hint_shortcut;
            _statusText.Foreground = _theme.TextSecondary;
        };
        var leftCard = BuildPaneCard(Properties.Resources.txt_tr_source_header, clearBtn, _sourceBox);
        Grid.SetColumn(leftCard, 0);
        grid.Children.Add(leftCard);

        _targetBox = CreateEditorBox(readOnly: true);
        var copyBtn = CreateSmallButton(Properties.Resources.txt_tr_btn_copy);
        copyBtn.Click += (_, _) => CopyTarget();
        var rightCard = BuildPaneCard(Properties.Resources.txt_tr_target_header, copyBtn, _targetBox);
        Grid.SetColumn(rightCard, 2);
        grid.Children.Add(rightCard);

        body.Children.Add(grid);
        UpdateCharCount();
    }

    private ComboBox CreateLangCombo(bool includeAuto)
    {
        var combo = _theme.CreateComboBox();
        combo.MinWidth = 170;
        if (includeAuto)
        {
            combo.Items.Add(new ComboBoxItem { Content = Properties.Resources.settings_fnmt_src_auto, Tag = "auto" });
        }

        foreach (var (code, label) in Languages)
        {
            combo.Items.Add(new ComboBoxItem { Content = label, Tag = code });
        }

        combo.SelectedIndex = 0;
        return combo;
    }

    private TextBox CreateEditorBox(bool readOnly)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = _theme.TextPrimary,
            CaretBrush = _theme.TextPrimary,
            FontSize = 14,
            IsReadOnly = readOnly,
            Padding = new Thickness(2),
        };
        ClipboardService.AttachExcludedCopy(box);
        return box;
    }

    private Button CreateSmallButton(string text)
    {
        var btn = _theme.CreateSecondaryButton(text);
        btn.Height = 26;
        btn.MinWidth = 54;
        btn.Padding = new Thickness(10, 0, 10, 0);
        btn.FontSize = 11.5;
        return btn;
    }

    private Border BuildPaneCard(string header, Button actionBtn, TextBox editor)
    {
        var dock = new DockPanel { LastChildFill = true };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(actionBtn, Dock.Right);
        top.Children.Add(actionBtn);
        top.Children.Add(new TextBlock
        {
            Text = header,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        dock.Children.Add(top);
        dock.Children.Add(editor);

        return new Border
        {
            Background = _theme.CardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Child = dock,
        };
    }

    private void SelectInitialLanguages()
    {
        string src = string.IsNullOrWhiteSpace(_settings.FirefoxNmtSourceLanguage)
            ? "auto"
            : _settings.FirefoxNmtSourceLanguage.Trim();
        SelectComboByTag(_sourceLang, src);

        string targetCode = "zh-Hans";
        try
        {
            targetCode = FirefoxNmtTranslator.ResolveLanguageCode(_settings.TargetLanguage);
        }
        catch (TranslatorException)
        {
        }

        SelectComboByTag(_targetLang, targetCode);
    }

    private static void SelectComboByTag(ComboBox combo, string code)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item
                && item.Tag is string tag
                && string.Equals(tag, code, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        combo.Items.Add(new ComboBoxItem { Content = code, Tag = code });
        combo.SelectedIndex = combo.Items.Count - 1;
    }

    private string SelectedSourceLang()
        => _sourceLang.SelectedItem is ComboBoxItem item && item.Tag is string tag ? tag : "auto";

    private string SelectedTargetLang()
        => _targetLang.SelectedItem is ComboBoxItem item && item.Tag is string tag ? tag : "zh-Hans";

    private void SwapLanguages()
    {
        string src = SelectedSourceLang();
        string dst = SelectedTargetLang();
        if (string.Equals(src, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string detected = FirefoxNmtTranslator.DetectSourceLanguage(_sourceBox.Text, dst);
            src = detected;
        }

        SelectComboByTag(_sourceLang, dst);
        SelectComboByTag(_targetLang, src);

        if (!string.IsNullOrWhiteSpace(_targetBox.Text))
        {
            _sourceBox.Text = _targetBox.Text;
            _targetBox.Clear();
            StartTranslateCurrent();
        }
    }

    private void UpdateCharCount()
    {
        int len = _sourceBox.Text?.Length ?? 0;
        _charCount.Text = Properties.Resources.settings_chars.Replace("{0}", len.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
    }

    private void CopyTarget()
    {
        if (string.IsNullOrEmpty(_targetBox.Text))
        {
            return;
        }

        try
        {
            ClipboardService.CopyText(_targetBox.Text);
            _statusText.Foreground = _theme.SuccessText;
            _statusText.Text = Properties.Resources.txt_tr_copied;
        }
        catch (Exception ex)
        {
            Log.Warn($"TextTranslate copy failed: {ex.Message}", typeof(TextTranslateWindow));
        }
    }

    private async Task TranslateCurrentAsync()
    {
        // Everything, including the setup that used to run before the try
        // (reading the source box, cancelling the previous request, disabling
        // the button), is guarded: callers fire-and-forget this task, and a
        // setup fault must surface in the status line / log, not the Dispatcher.
        CancellationTokenSource? cts = null;
        var sw = Stopwatch.StartNew();
        try
        {
            string input = _sourceBox.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(input))
            {
                _targetBox.Clear();
                return;
            }

            CancelActive();
            cts = new CancellationTokenSource();
            _activeCts = cts;
            var token = cts.Token;

            string sourceLang = SelectedSourceLang();
            string targetLang = SelectedTargetLang();

            _translateBtn.IsEnabled = false;
            _statusText.Foreground = _theme.TextSecondary;
            _statusText.Text = Properties.Resources.tr_busy_translate;

            var translator = FirefoxNmtTranslatorCache.GetOrCreate(
                _settings.FirefoxNmtModelDir,
                sourceLang,
                _settings.FirefoxNmtOfflineMode);

            string[] lines = input.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var requestSettings = _settings.Clone();
            requestSettings.TranslatorProvider = TranslatorProvider.FirefoxNmt;
            requestSettings.FirefoxNmtSourceLanguage = sourceLang;
            requestSettings.TargetLanguage = targetLang;

            string? warningText = null;
            var translated = await Task.Run(
                () => TranslationPipeline.TranslateAsync(
                    translator,
                    requestSettings,
                    lines,
                    progress: null,
                    onPartialFallback: (failed, total) =>
                        warningText = TranslatorBatch.FormatPartialFallback(failed, total),
                    cancellationToken: token),
                token).ConfigureAwait(true);

            if (token.IsCancellationRequested)
            {
                // Superseded by a newer request (or window closed) while the
                // pipeline ignored the token: do not overwrite newer state.
                return;
            }

            sw.Stop();
            _targetBox.Text = string.Join(Environment.NewLine, translated);
            if (string.IsNullOrEmpty(warningText))
            {
                _statusText.Foreground = _theme.TextSecondary;
                _statusText.Text = string.Create(
                    CultureInfo.CurrentCulture,
                    $"{Properties.Resources.txt_tr_done} · {sw.ElapsedMilliseconds} ms");
            }
            else
            {
                _statusText.Foreground = _theme.WarningText;
                _statusText.Text = warningText;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded / window closed: not an error, and SafeFireAndForget
            // would not log it either.
        }
        catch (Exception ex)
        {
            sw.Stop();
            if (cts is not { IsCancellationRequested: true })
            {
                _statusText.Foreground = _theme.ErrorText;
                _statusText.Text = ex.Message;
            }
        }
        finally
        {
            if (cts != null)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;

                    // Only the current request re-enables the button; a
                    // superseded request finishing late must not enable it
                    // while its replacement is still running.
                    _translateBtn.IsEnabled = true;
                }

                cts.Dispose();
            }
        }
    }

    private void CancelActive()
    {
        var cts = _activeCts;
        _activeCts = null;
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                // A cancellation callback throwing must not escape the Closed
                // handler / TranslateCurrentAsync setup.
                Log.Warn($"TextTranslate cancel failed: {ex.Message}", typeof(TextTranslateWindow));
            }
        }
    }
}
