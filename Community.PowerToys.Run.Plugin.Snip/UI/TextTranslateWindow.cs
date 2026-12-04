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

    private readonly SnipSettings _settings;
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
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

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

    public void SetSourceAndTranslate(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        _sourceBox.Text = text.Trim();
        _ = TranslateCurrentAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _sourceBox.Focus();
        _sourceBox.CaretIndex = _sourceBox.Text.Length;

        if (_settings.PrewarmTranslatorOnTranslate && _settings.TranslatorProvider == TranslatorProvider.FirefoxNmt)
        {
            string target = SelectedTargetLang();
            var translator = FirefoxNmtTranslatorCache.GetOrCreate(
                _settings.FirefoxNmtModelDir,
                SelectedSourceLang(),
                _settings.FirefoxNmtOfflineMode);
            _ = translator.PrewarmAsync(target);
        }

        if (!string.IsNullOrWhiteSpace(_sourceBox.Text))
        {
            _ = TranslateCurrentAsync();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            _ = TranslateCurrentAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void BuildUi()
    {
        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(14) };
        Content = root;

        // Top toolbar: Source lang <-> Target lang + Translate button.
        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(topBar, Dock.Top);

        _translateBtn = new Button
        {
            Content = Properties.Resources.txt_tr_btn_translate,
            Padding = new Thickness(16, 6, 16, 6),
            Background = new SolidColorBrush(Color.FromRgb(0x00, 0x67, 0xC0)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontWeight = FontWeights.SemiBold,
        };
        _translateBtn.Click += async (_, _) => await TranslateCurrentAsync().ConfigureAwait(true);
        DockPanel.SetDock(_translateBtn, Dock.Right);
        topBar.Children.Add(_translateBtn);

        var langBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _sourceLang = CreateLangCombo(includeAuto: true);
        _swapBtn = new Button
        {
            Content = "⇄",
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF6)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD8, 0xD8, 0xDF)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = Properties.Resources.txt_tr_btn_swap,
        };
        _swapBtn.Click += (_, _) => SwapLanguages();

        _targetLang = CreateLangCombo(includeAuto: false);

        langBar.Children.Add(_sourceLang);
        langBar.Children.Add(_swapBtn);
        langBar.Children.Add(_targetLang);
        topBar.Children.Add(langBar);
        root.Children.Add(topBar);

        // Bottom status bar.
        var statusBar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(statusBar, Dock.Bottom);

        _charCount = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(110, 110, 118)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(_charCount, Dock.Right);
        statusBar.Children.Add(_charCount);

        _statusText = new TextBlock
        {
            Text = Properties.Resources.txt_tr_hint_shortcut,
            Foreground = new SolidColorBrush(Color.FromRgb(110, 110, 118)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        statusBar.Children.Add(_statusText);
        root.Children.Add(statusBar);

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
            _statusText.Foreground = new SolidColorBrush(Color.FromRgb(110, 110, 118));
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

        root.Children.Add(grid);
        UpdateCharCount();
    }

    private static ComboBox CreateLangCombo(bool includeAuto)
    {
        var combo = new ComboBox
        {
            MinWidth = 170,
            Padding = new Thickness(8, 5, 8, 5),
        };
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

    private static TextBox CreateEditorBox(bool readOnly)
        => new()
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = 14,
            IsReadOnly = readOnly,
            Padding = new Thickness(2),
        };

    private static Button CreateSmallButton(string text)
        => new()
        {
            Content = text,
            Padding = new Thickness(8, 2, 8, 2),
            FontSize = 11.5,
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF6)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD8, 0xD8, 0xDF)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };

    private static Border BuildPaneCard(string header, Button actionBtn, TextBox editor)
    {
        var dock = new DockPanel { LastChildFill = true };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(actionBtn, Dock.Right);
        top.Children.Add(actionBtn);
        top.Children.Add(new TextBlock
        {
            Text = header,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 98)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        dock.Children.Add(top);
        dock.Children.Add(editor);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xFA, 0xFC)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDF, 0xDF, 0xE6)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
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
            _ = TranslateCurrentAsync();
        }
    }

    private void UpdateCharCount()
    {
        int len = _sourceBox.Text?.Length ?? 0;
        _charCount.Text = string.Create(CultureInfo.CurrentCulture, $"{len} chars");
    }

    private void CopyTarget()
    {
        if (string.IsNullOrEmpty(_targetBox.Text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(_targetBox.Text);
            _statusText.Foreground = new SolidColorBrush(Color.FromRgb(40, 120, 60));
            _statusText.Text = Properties.Resources.txt_tr_copied;
        }
        catch (Exception ex)
        {
            Log.Warn($"TextTranslate copy failed: {ex.Message}", typeof(TextTranslateWindow));
        }
    }

    private async Task TranslateCurrentAsync()
    {
        string input = _sourceBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            _targetBox.Clear();
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        var token = cts.Token;

        string sourceLang = SelectedSourceLang();
        string targetLang = SelectedTargetLang();

        _translateBtn.IsEnabled = false;
        _statusText.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
        _statusText.Text = Properties.Resources.tr_busy_translate;

        var sw = Stopwatch.StartNew();
        try
        {
            var translator = FirefoxNmtTranslatorCache.GetOrCreate(
                _settings.FirefoxNmtModelDir,
                sourceLang,
                _settings.FirefoxNmtOfflineMode);

            string[] lines = input.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var requestSettings = _settings.Clone();
            requestSettings.TranslatorProvider = TranslatorProvider.FirefoxNmt;
            requestSettings.FirefoxNmtSourceLanguage = sourceLang;
            requestSettings.TargetLanguage = targetLang;

            var translated = await Task.Run(
                () => TranslationPipeline.TranslateAsync(translator, requestSettings, lines, progress: null, token),
                token).ConfigureAwait(true);

            sw.Stop();
            _targetBox.Text = string.Join(Environment.NewLine, translated);
            _statusText.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
            _statusText.Text = string.Create(
                CultureInfo.CurrentCulture,
                $"{Properties.Resources.txt_tr_done} · {sw.ElapsedMilliseconds} ms");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            sw.Stop();
            _statusText.Foreground = new SolidColorBrush(Color.FromRgb(180, 60, 40));
            _statusText.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }

            cts.Dispose();
            _translateBtn.IsEnabled = true;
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
        }
    }
}
