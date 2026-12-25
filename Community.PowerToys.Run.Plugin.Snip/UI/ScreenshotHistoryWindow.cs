// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
/// Screenshot-history window: recent captures (recording is opt-in and only
/// fresh captures are recorded) with thumbnails, each reopenable in the
/// editor or copyable / savable / pinnable / deletable without
/// re-capturing. Thumbnails are decrypted in memory only — no plaintext
/// image files are written for display. Dropping an image file onto the
/// window opens it in the editor; editing it does not add it to history.
/// </summary>
public sealed class ScreenshotHistoryWindow : Window
{
    private readonly FluentSettingsTheme _theme = FluentSettingsTheme.Detect();
    private readonly StackPanel _list = new StackPanel();
    private readonly TextBlock _status = new TextBlock();

    // Decoded thumbnails by entry id. Entries are immutable once recorded,
    // so a thumbnail never changes under its id; refreshes (Loaded +
    // Activated + re-activation can fire several in a row) reuse the decode
    // instead of re-reading, decrypting, and decoding every thumbnail each
    // time. Pruned to the listed ids on every refresh that rebuilds rows,
    // so decrypted thumbnails are retained no longer than the rows that
    // displayed them. Guarded by _thumbnailCacheGate (refresh work runs on
    // the thread pool); decoding itself happens outside the lock.
    private readonly Dictionary<string, BitmapSource?> _thumbnailCache = new(StringComparer.Ordinal);
    private readonly object _thumbnailCacheGate = new();

    private readonly TextBox _searchBox;
    private readonly Button _starredToggleBtn;
    private volatile bool _starredOnly;
    private volatile string _searchQuery = string.Empty;
    private SnipSettings _settings;
    private Action<string, string> _notify;
    private int _refreshGeneration;

    // Signature of the rows currently displayed (entry ids in order +
    // status inputs). Written on the UI thread when rows are applied, read
    // on the thread pool to skip a rebuild when nothing changed; a stale
    // read only costs a redundant refresh, never a missed one, because the
    // generation guard still decides which refresh reaches the UI.
    private string? _lastRefreshSignature;

    public ScreenshotHistoryWindow(SnipSettings settings, Action<string, string> notify)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        _settings = settings.Clone();
        _notify = notify;

        Title = Properties.Resources.history_window_title;
        Width = 680;
        Height = 560;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        AllowDrop = true;
        FontFamily = FluentSettingsTheme.BodyFont;
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        _theme.ApplyWindowChrome(this);

        var root = new DockPanel { LastChildFill = true };
        Content = root;

        _status.Foreground = _theme.TextSecondary;
        _status.FontSize = 12;
        _status.TextWrapping = TextWrapping.Wrap;
        var footer = new Border
        {
            Background = _theme.FooterBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 10),
            Child = _status,
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new Grid { Margin = new Thickness(14, 14, 14, 10) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(body);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var clearAll = _theme.CreateSecondaryButton(Properties.Resources.history_clear_all);
        clearAll.Click += (_, _) =>
            SafeFireAndForget.Run(() => ClearAllAsync(), "ScreenshotHistoryWindow.ClearAllAsync", typeof(ScreenshotHistoryWindow));
        DockPanel.SetDock(clearAll, Dock.Right);
        header.Children.Add(clearAll);
        header.Children.Add(new TextBlock
        {
            Text = Properties.Resources.history_drop_hint,
            Foreground = _theme.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetRow(header, 0);
        body.Children.Add(header);

        // Keyword search over date / size / source / favorite (ScreenshotHistoryFilter).
        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var searchLabel = new TextBlock
        {
            Text = Properties.Resources.history_search_label,
            Foreground = _theme.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(searchLabel, Dock.Left);
        searchRow.Children.Add(searchLabel);

        _starredToggleBtn = _theme.CreateSecondaryButton(Properties.Resources.history_filter_starred);
        _starredToggleBtn.Margin = new Thickness(8, 0, 0, 0);
        _starredToggleBtn.Click += (_, _) =>
        {
            _starredOnly = !_starredOnly;
            _starredToggleBtn.Background = _starredOnly ? _theme.Accent : _theme.ControlBg;
            _starredToggleBtn.Foreground = _starredOnly ? _theme.AccentText : _theme.TextPrimary;
            _starredToggleBtn.BorderBrush = _starredOnly ? _theme.Accent : _theme.ControlBorder;
            SafeFireAndForget.Run(
                () => RefreshAsync(),
                "ScreenshotHistoryWindow.RefreshAsync (starred)",
                typeof(ScreenshotHistoryWindow));
        };
        DockPanel.SetDock(_starredToggleBtn, Dock.Right);
        searchRow.Children.Add(_starredToggleBtn);

        _searchBox = _theme.CreateTextBox();
        _searchBox.ToolTip = Properties.Resources.history_search_hint;
        System.Windows.Automation.AutomationProperties.SetName(
            _searchBox,
            Properties.Resources.history_search_label);
        _searchBox.TextChanged += (_, _) =>
        {
            _searchQuery = _searchBox.Text;
            SafeFireAndForget.Run(
                () => RefreshAsync(),
                "ScreenshotHistoryWindow.RefreshAsync (search)",
                typeof(ScreenshotHistoryWindow));
        };
        searchRow.Children.Add(_searchBox);
        Grid.SetRow(searchRow, 1);
        body.Children.Add(searchRow);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _list,
        };
        Grid.SetRow(scroll, 2);
        body.Children.Add(scroll);

        DragOver += OnDragOver;
        Drop += OnDrop;
        Loaded += (_, _) =>
            SafeFireAndForget.Run(() => RefreshAsync(), "ScreenshotHistoryWindow.RefreshAsync (loaded)", typeof(ScreenshotHistoryWindow));

        // Returning from the editor may have recorded a new entry.
        Activated += (_, _) =>
            SafeFireAndForget.Run(() => RefreshAsync(), "ScreenshotHistoryWindow.RefreshAsync (activated)", typeof(ScreenshotHistoryWindow));
    }

    /// <summary>
    /// Refreshes the settings/notify snapshot when the singleton window is
    /// re-activated, so it never edits/reopens with the settings from its
    /// first opening. Must run on the window's dispatcher.
    /// </summary>
    internal void UpdateSettings(SnipSettings settings, Action<string, string> notify)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notify);
        _settings = settings.Clone();
        _notify = notify;
        SafeFireAndForget.Run(
            () => RefreshAsync(),
            "ScreenshotHistoryWindow.RefreshAsync (re-activated)",
            typeof(ScreenshotHistoryWindow));
    }

    // Store mutations take a cross-process lock with a bounded wait; run
    // them off the UI thread so a slow peer cannot freeze the window.
    // Clearing is irreversible (the encrypted entries are deleted), so it
    // asks first — a stray click on "Clear all" must not wipe the history.
    // The settings-page clear entry lives in SnipSettingsWindow.Tabs
    // (another group's file) and still needs the same confirmation there.
    private async Task ClearAllAsync()
    {
        var answer = MessageBox.Show(
            this,
            $"{Properties.Resources.settings_history_clear}?",
            Properties.Resources.history_window_title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        bool cleared = await Task.Run(() => ScreenshotHistoryStore.Default.Clear()).ConfigureAwait(true);
        if (!cleared)
        {
            _notify(Properties.Resources.settings_history_clear_failed, string.Empty);
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task DeleteEntryAsync(ScreenshotHistoryEntry entry)
    {
        bool deleted = await Task.Run(() => ScreenshotHistoryStore.Default.Delete(entry.Id)).ConfigureAwait(true);
        if (!deleted)
        {
            _notify(Properties.Resources.settings_history_clear_failed, string.Empty);
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task RefreshAsync()
    {
        int generation = ++_refreshGeneration;
        var refresh = await Task.Run(() =>
        {
            var store = ScreenshotHistoryStore.Default;
            var allEntries = store.List(_settings.HistoryRetentionDays);
            string query = _searchQuery;
            bool starredOnly = _starredOnly;
            var filteredByQuery = ScreenshotHistoryFilter.Filter(allEntries, query, DateTimeOffset.Now);
            var entries = starredOnly
                ? filteredByQuery.Where(e => e.IsPinned).ToList()
                : filteredByQuery;

            // Settle the legacy history-default migration so the status
            // line reflects the resolved opt-in state, not a stale
            // in-memory legacy default. The already-listed entries answer
            // the has-entries probe: store.Count would re-run the whole
            // List() maintenance pass (index parse, file probes, orphan
            // sweep) just to count them again.
            SnipSettingsPersister.MigrateLegacyHistoryDefault(
                _settings,
                () => allEntries.Count > 0);

            // Loaded, Activated, and re-activation each trigger a refresh;
            // when the listed entries and the status inputs are unchanged,
            // the displayed rows are already correct — skip re-decoding
            // thumbnails and rebuilding every row.
            string signature = BuildRefreshSignature(entries, _settings.HistoryEnabled, _settings.UiLanguage, starredOnly, _settings.HistoryRetentionDays)
                + "|" + query + "|" + allEntries.Count.ToString(CultureInfo.InvariantCulture);
            if (signature == _lastRefreshSignature)
            {
                return ((string Signature, int TotalCount, List<(ScreenshotHistoryEntry Entry, BitmapSource? Thumbnail)> Rows)?)null;
            }

            var rows = new List<(ScreenshotHistoryEntry Entry, BitmapSource? Thumbnail)>(entries.Count);
            foreach (var entry in entries)
            {
                rows.Add((entry, GetOrDecodeThumbnail(store, entry.Id)));
            }

            PruneThumbnailCache(allEntries);
            return (signature, allEntries.Count, rows);
        }).ConfigureAwait(true);

        if (refresh == null || generation != _refreshGeneration || !IsLoaded)
        {
            return;
        }

        var (appliedSignature, totalCount, rows) = refresh.Value;
        _lastRefreshSignature = appliedSignature;
        _list.Children.Clear();
        if (rows.Count == 0)
        {
            _list.Children.Add(new TextBlock
            {
                Text = totalCount == 0
                    ? Properties.Resources.history_empty
                    : Properties.Resources.history_no_matches,
                Foreground = _theme.TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 12, 4, 0),
            });
        }

        foreach (var (entry, thumbnail) in rows)
        {
            _list.Children.Add(BuildRow(entry, thumbnail));
        }

        _status.Text = _settings.HistoryEnabled
            ? string.Empty
            : Properties.Resources.history_disabled_hint;
    }

    private UIElement BuildRow(ScreenshotHistoryEntry entry, BitmapSource? thumbnail)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbHost = new Border
        {
            Background = _theme.SubCardBg,
            BorderBrush = _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Height = 76,
            Child = new Image
            {
                Source = thumbnail,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        thumbHost.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                EditEntry(entry);
            }
        };
        Grid.SetColumn(thumbHost, 0);
        grid.Children.Add(thumbHost);

        string prefix = entry.IsPinned ? "★ " : string.Empty;
        string meta = string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix}{entry.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {entry.PixelWidth}×{entry.PixelHeight} · {FormatSize(entry.ByteSize)} · {OriginLabel(entry.Origin)}");
        var metaText = new TextBlock
        {
            Text = meta,
            Foreground = _theme.TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
        };
        Grid.SetColumn(metaText, 1);
        grid.Children.Add(metaText);

        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 230,
        };
        var pinToggleBtn = ActionButton(
            entry.IsPinned ? Properties.Resources.history_action_unstar : Properties.Resources.history_action_star,
            () => SafeFireAndForget.Run(() => TogglePinnedAsync(entry), "ScreenshotHistoryWindow.TogglePinnedAsync", typeof(ScreenshotHistoryWindow)));
        if (entry.IsPinned)
        {
            pinToggleBtn.BorderBrush = _theme.Accent;
            pinToggleBtn.Foreground = _theme.Accent;
        }

        actions.Children.Add(pinToggleBtn);
        actions.Children.Add(ActionButton(Properties.Resources.history_action_edit, () => EditEntry(entry)));
        actions.Children.Add(ActionButton(
            Properties.Resources.history_action_copy,
            () => SafeFireAndForget.Run(() => CopyEntryAsync(entry), "ScreenshotHistoryWindow.CopyEntryAsync", typeof(ScreenshotHistoryWindow))));
        actions.Children.Add(ActionButton(
            Properties.Resources.history_action_save,
            () => SafeFireAndForget.Run(() => SaveEntryAsync(entry), "ScreenshotHistoryWindow.SaveEntryAsync", typeof(ScreenshotHistoryWindow))));
        actions.Children.Add(ActionButton(
            Properties.Resources.history_action_pin,
            () => SafeFireAndForget.Run(() => PinEntryAsync(entry), "ScreenshotHistoryWindow.PinEntryAsync", typeof(ScreenshotHistoryWindow))));
        actions.Children.Add(ActionButton(
            Properties.Resources.history_action_delete,
            () => SafeFireAndForget.Run(() => DeleteEntryAsync(entry), "ScreenshotHistoryWindow.DeleteEntryAsync", typeof(ScreenshotHistoryWindow))));
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border
        {
            Background = _theme.CardBg,
            BorderBrush = entry.IsPinned ? _theme.Accent : _theme.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid,
        };
    }

    private async Task TogglePinnedAsync(ScreenshotHistoryEntry entry)
    {
        bool ok = await Task.Run(() => ScreenshotHistoryStore.Default.SetPinned(entry.Id, !entry.IsPinned)).ConfigureAwait(true);
        if (!ok)
        {
            _notify(Properties.Resources.msg_history_entry_unavailable, string.Empty);
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    private Button ActionButton(string text, Action onClick)
    {
        var button = _theme.CreateSecondaryButton(text);
        button.Margin = new Thickness(0, 0, 6, 6);
        button.Padding = new Thickness(10, 4, 10, 4);
        button.Click += (_, _) => onClick();
        return button;
    }

    private void EditEntry(ScreenshotHistoryEntry entry)
        => SnipController.StartHistoryEntryEdit(_settings.Clone(), _notify, entry.Id);

    private async Task CopyEntryAsync(ScreenshotHistoryEntry entry)
    {
        var (bitmap, png) = await LoadEntryImageAsync(entry).ConfigureAwait(true);
        if (bitmap == null || png == null)
        {
            _notify(Properties.Resources.msg_history_entry_unavailable, string.Empty);
            return;
        }

        bool copied = await ClipboardService.CopyBitmapAsync(bitmap, png).ConfigureAwait(true);
        _notify(
            copied ? Properties.Resources.msg_copied : Properties.Resources.ocr_copy_failed,
            string.Empty);
    }

    private async Task SaveEntryAsync(ScreenshotHistoryEntry entry)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Properties.Resources.save_dialog_title,
            DefaultExt = PngEncoder.ExtensionFor(_settings.DefaultSaveFormat),
            FileName = ScreenshotFileSaver.BuildFileName(
                _settings.FileNameTemplate,
                entry.PixelWidth,
                entry.PixelHeight,
                PngEncoder.ExtensionFor(_settings.DefaultSaveFormat)),
            Filter = Properties.Resources.save_dialog_filter,
            FilterIndex = PngEncoder.SaveDialogFilterIndex(_settings.DefaultSaveFormat),
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var (bitmap, png) = await LoadEntryImageAsync(entry).ConfigureAwait(true);
        if (bitmap == null || png == null)
        {
            _notify(Properties.Resources.msg_history_entry_unavailable, string.Empty);
            return;
        }

        string path = dialog.FileName;
        try
        {
            if (PngEncoder.FormatFromPath(path) == ImageFileFormat.Png)
            {
                await File.WriteAllBytesAsync(path, png).ConfigureAwait(true);
            }
            else
            {
                await PngEncoder.EncodeToFileAsync(
                    bitmap,
                    path,
                    PngEncoder.FormatFromPath(path),
                    _settings.JpegQuality).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history save failed: {ex.Message}", ex, GetType());
            _notify(Properties.Resources.msg_failed, ex.Message);
            return;
        }

        _notify(Properties.Resources.msg_saved, path);
        ScreenshotFileSaver.MaybeOpenFolderAfterSave(_settings, path);
    }

    private async Task PinEntryAsync(ScreenshotHistoryEntry entry)
    {
        var (bitmap, _) = await LoadEntryImageAsync(entry).ConfigureAwait(true);
        if (bitmap == null)
        {
            _notify(Properties.Resources.msg_history_entry_unavailable, string.Empty);
            return;
        }

        // Synchronous window construction: guard it like the translate
        // window's pin so a ctor/Show failure is logged + notified instead
        // of escaping as an unhandled Dispatcher exception.
        PinImageWindow? pin = null;
        try
        {
            pin = new PinImageWindow(bitmap, _settings);
            pin.Show();
            pin.Activate();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip history pin failed: {ex.Message}", ex, GetType());
            try
            {
                pin?.Close();
            }
            catch
            {
                // Half-shown window refusing to close: keep the original failure.
            }

            _notify(Properties.Resources.msg_failed, ex.Message);
        }
    }

    /// <summary>Decrypts and decodes the original image off the UI thread.</summary>
    private static Task<(BitmapSource? Bitmap, byte[]? Png)> LoadEntryImageAsync(ScreenshotHistoryEntry entry)
        => Task.Run(() =>
        {
            byte[]? png = ScreenshotHistoryStore.Default.GetImagePng(entry.Id);
            if (png == null)
            {
                return ((BitmapSource?)null, (byte[]?)null);
            }

            var (bitmap, _) = ImageFileLoader.DecodeBytes(png);
            return (bitmap, bitmap == null ? null : png);
        });

    /// <summary>
    /// Identity of everything a refresh renders: entry ids in display order
    /// (entry metadata and thumbnails are immutable per id), the opt-in
    /// state behind the status line, and the language/culture behind the
    /// row labels (UI language is a resource-culture override, not
    /// <see cref="CultureInfo.CurrentCulture"/>).
    /// </summary>
    private static string BuildRefreshSignature(
        IReadOnlyList<ScreenshotHistoryEntry> entries,
        bool historyEnabled,
        string uiLanguage,
        bool starredOnly,
        int retentionDays)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{historyEnabled}|{uiLanguage}|{starredOnly}|{retentionDays}|{CultureInfo.CurrentCulture.Name}|{string.Join('|', entries.Select(e => e.IsPinned ? e.Id + "*" : e.Id))}");

    private BitmapSource? GetOrDecodeThumbnail(ScreenshotHistoryStore store, string id)
    {
        lock (_thumbnailCacheGate)
        {
            if (_thumbnailCache.TryGetValue(id, out var cached))
            {
                return cached;
            }
        }

        var thumbnail = DecodeThumbnail(store.GetThumbnailPng(id));
        lock (_thumbnailCacheGate)
        {
            _thumbnailCache[id] = thumbnail;
        }

        return thumbnail;
    }

    private void PruneThumbnailCache(IReadOnlyList<ScreenshotHistoryEntry> entries)
    {
        lock (_thumbnailCacheGate)
        {
            if (_thumbnailCache.Count <= entries.Count)
            {
                return;
            }

            var listed = new HashSet<string>(entries.Select(e => e.Id), StringComparer.Ordinal);
            var stale = _thumbnailCache.Keys.Where(id => !listed.Contains(id)).ToList();
            foreach (string id in stale)
            {
                _thumbnailCache.Remove(id);
            }
        }
    }

    private static BitmapSource? DecodeThumbnail(byte[]? thumbnailPng)
    {
        if (thumbnailPng == null || thumbnailPng.Length == 0)
        {
            return null;
        }

        var (bitmap, _) = ImageFileLoader.DecodeBytes(thumbnailPng);
        return bitmap;
    }

    // Clipboard/file/history labels only occur on entries recorded by older
    // versions; new recordings are always captures.
    private static string OriginLabel(ImageEditOrigin origin) => origin switch
    {
        ImageEditOrigin.Clipboard => Properties.Resources.history_source_clipboard,
        ImageEditOrigin.File => Properties.Resources.history_source_file,
        ImageEditOrigin.History => Properties.Resources.history_source_history,
        _ => Properties.Resources.history_source_capture,
    };

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.CurrentCulture, $"{bytes} B");
        }

        if (bytes < 1024 * 1024)
        {
            return string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024.0:F0} KB");
        }

        return string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024.0 * 1024):F1} MB");
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = TryGetDroppedImagePaths(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var paths = TryGetDroppedImagePaths(e);
        if (paths.Count > 0)
        {
            SnipController.StartImageFilesEdit(_settings.Clone(), _notify, paths);
        }

        e.Handled = true;
    }

    private static System.Collections.Generic.List<string> TryGetDroppedImagePaths(DragEventArgs e)
    {
        try
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)
                && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                return files.Where(ImageFileLoader.IsSupportedExtension).ToList();
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            Log.Warn($"Snip history drop failed: {ex.Message}", typeof(ScreenshotHistoryWindow));
        }

        return [];
    }
}
