// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Why one hotkey binding is not usable.</summary>
internal enum HotkeyBindingErrorKind
{
    /// <summary>The text is not a valid modifier+key combination.</summary>
    InvalidFormat,

    /// <summary>Another Snip action already uses the same combination.</summary>
    Duplicate,
}

/// <summary>
/// One validation problem. For <see cref="HotkeyBindingErrorKind.Duplicate"/>,
/// <see cref="OtherAction"/> is the action that claimed the combination first
/// and <see cref="Hotkey"/> its normalized display form; for invalid format,
/// <see cref="Detail"/> carries the parser's explanation.
/// </summary>
internal sealed record HotkeyBindingError(
    HotkeyAction Action,
    HotkeyBindingErrorKind Kind,
    HotkeyAction? OtherAction = null,
    string? Hotkey = null,
    string? Detail = null);

/// <summary>
/// Maps <see cref="HotkeyAction"/>s to their persisted settings fields and
/// validates a whole binding set. Validation covers format and conflicts
/// <em>within</em> Snip only: combinations already owned by other apps or by
/// PowerToys itself cannot be detected ahead of time — those surface as a
/// RegisterHotKey failure (and a notification) when registration is attempted.
/// </summary>
internal static class HotkeyBindings
{
    /// <summary>Every action, in settings-page order.</summary>
    public static IReadOnlyList<HotkeyAction> All { get; } =
    [
        HotkeyAction.Region,
        HotkeyAction.FullScreen,
        HotkeyAction.ActiveWindow,
        HotkeyAction.History,
        HotkeyAction.ClipboardEdit,
        HotkeyAction.RepeatLastSelection,
    ];

    /// <summary>Localized action name for settings rows and notifications.</summary>
    public static string Label(HotkeyAction action) => action switch
    {
        HotkeyAction.FullScreen => Properties.Resources.opt_hotkey_fullscreen_label,
        HotkeyAction.ActiveWindow => Properties.Resources.opt_hotkey_window_label,
        HotkeyAction.History => Properties.Resources.opt_hotkey_history_label,
        HotkeyAction.ClipboardEdit => Properties.Resources.opt_hotkey_clipboard_label,
        HotkeyAction.RepeatLastSelection => Properties.Resources.opt_hotkey_repeat_label,
        _ => Properties.Resources.opt_hotkey_label,
    };

    /// <summary>
    /// Persisted AdditionalOptions key. Region keeps the historical
    /// <c>GlobalHotkey</c> key so existing settings carry over unchanged.
    /// </summary>
    public static string OptionKey(HotkeyAction action) => action switch
    {
        HotkeyAction.FullScreen => "FullScreenHotkey",
        HotkeyAction.ActiveWindow => "WindowHotkey",
        HotkeyAction.History => "HistoryHotkey",
        HotkeyAction.ClipboardEdit => "ClipboardHotkey",
        HotkeyAction.RepeatLastSelection => "RepeatSelectionHotkey",
        _ => "GlobalHotkey",
    };

    public static string Get(SnipSettings settings, HotkeyAction action)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return action switch
        {
            HotkeyAction.FullScreen => settings.FullScreenHotkey ?? string.Empty,
            HotkeyAction.ActiveWindow => settings.WindowHotkey ?? string.Empty,
            HotkeyAction.History => settings.HistoryHotkey ?? string.Empty,
            HotkeyAction.ClipboardEdit => settings.ClipboardHotkey ?? string.Empty,
            HotkeyAction.RepeatLastSelection => settings.RepeatSelectionHotkey ?? string.Empty,
            _ => settings.GlobalHotkey ?? string.Empty,
        };
    }

    public static void Set(SnipSettings settings, HotkeyAction action, string hotkey)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string value = hotkey ?? string.Empty;
        switch (action)
        {
            case HotkeyAction.FullScreen:
                settings.FullScreenHotkey = value;
                break;
            case HotkeyAction.ActiveWindow:
                settings.WindowHotkey = value;
                break;
            case HotkeyAction.History:
                settings.HistoryHotkey = value;
                break;
            case HotkeyAction.ClipboardEdit:
                settings.ClipboardHotkey = value;
                break;
            case HotkeyAction.RepeatLastSelection:
                settings.RepeatSelectionHotkey = value;
                break;
            default:
                settings.GlobalHotkey = value;
                break;
        }
    }

    /// <summary>Snapshot of every binding in <paramref name="settings"/>.</summary>
    public static IReadOnlyDictionary<HotkeyAction, string> FromSettings(SnipSettings settings)
    {
        var map = new Dictionary<HotkeyAction, string>();
        foreach (var action in All)
        {
            map[action] = Get(settings, action);
        }

        return map;
    }

    /// <summary>
    /// True when two binding sets would register identically: every action
    /// compares equal after <see cref="HotkeyParser.Normalize"/> (so aliases
    /// like <c>Control+S</c> vs <c>Ctrl+S</c> and modifier order do not count
    /// as a change), and a missing entry counts as empty/disabled. Used to
    /// skip re-registration when UpdateSettings fires for an unrelated
    /// settings change (e.g. LastSelection persisted after every capture).
    /// </summary>
    public static bool AreEqual(
        IReadOnlyDictionary<HotkeyAction, string>? left,
        IReadOnlyDictionary<HotkeyAction, string>? right)
    {
        if (left == null || right == null)
        {
            return left == null && right == null;
        }

        foreach (var action in All)
        {
            left.TryGetValue(action, out string? a);
            right.TryGetValue(action, out string? b);
            if (!string.Equals(
                    HotkeyParser.Normalize(a ?? string.Empty),
                    HotkeyParser.Normalize(b ?? string.Empty),
                    StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates format and intra-plugin duplicates. Empty bindings are
    /// disabled and always valid. Duplicates are compared by parsed
    /// modifiers+virtual-key, so aliases (<c>Control+S</c> vs <c>Ctrl+S</c>,
    /// modifier order) still collide. Returns one error per problem binding;
    /// an empty list means the set can be registered as-is.
    /// </summary>
    public static IReadOnlyList<HotkeyBindingError> Validate(
        IReadOnlyDictionary<HotkeyAction, string> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var errors = new List<HotkeyBindingError>();
        var claimed = new Dictionary<(uint Modifiers, uint VirtualKey), HotkeyAction>();
        foreach (var action in All)
        {
            if (!bindings.TryGetValue(action, out string? text)
                || string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (!HotkeyParser.TryParse(text, out uint modifiers, out uint virtualKey, out string? parseError))
            {
                errors.Add(new HotkeyBindingError(
                    action,
                    HotkeyBindingErrorKind.InvalidFormat,
                    Detail: parseError));
                continue;
            }

            if (claimed.TryGetValue((modifiers, virtualKey), out var other))
            {
                errors.Add(new HotkeyBindingError(
                    action,
                    HotkeyBindingErrorKind.Duplicate,
                    OtherAction: other,
                    Hotkey: HotkeyParser.Normalize(text)));
                continue;
            }

            claimed[(modifiers, virtualKey)] = action;
        }

        return errors;
    }

    /// <summary>Localized one-line description of a validation error.</summary>
    public static string Describe(HotkeyBindingError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Kind == HotkeyBindingErrorKind.Duplicate
            ? Properties.Resources.settings_hotkey_conflict
                .Replace("{0}", Label(error.Action), StringComparison.Ordinal)
                .Replace("{1}", Label(error.OtherAction ?? error.Action), StringComparison.Ordinal)
                .Replace("{2}", error.Hotkey ?? string.Empty, StringComparison.Ordinal)
            : Properties.Resources.settings_hotkey_invalid_action
                .Replace("{0}", Label(error.Action), StringComparison.Ordinal)
                .Replace(
                    "{1}",
                    string.IsNullOrWhiteSpace(error.Detail)
                        ? Properties.Resources.settings_hotkey_invalid
                        : error.Detail,
                    StringComparison.Ordinal);
    }
}
