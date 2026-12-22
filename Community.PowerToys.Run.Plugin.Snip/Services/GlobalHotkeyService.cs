// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>One binding that could not be registered, with the reason.</summary>
internal sealed record HotkeyRegistrationFailure(HotkeyAction Action, string Hotkey, string Error);

/// <summary>
/// De-duplicates hotkey registration failure notifications: the same
/// (action, hotkey, error) is reported once until that action registers
/// successfully or its binding changes, so a persistent conflict does not
/// pop a notification on every unrelated settings update. Pure logic,
/// thread-safe; the caller decides what to notify from the returned subset.
/// </summary>
internal sealed class HotkeyFailureNotifier
{
    private readonly object _sync = new();
    private readonly Dictionary<HotkeyAction, (string Hotkey, string Error)> _reported = new();
    private string? _reportedBatchError;

    /// <summary>
    /// Records one registration round and returns the failures that have not
    /// been reported yet. Actions absent from <paramref name="failures"/>
    /// registered (or were disabled) this round, so their remembered failure
    /// is forgotten — if the same binding later fails again it re-notifies.
    /// </summary>
    public IReadOnlyList<HotkeyRegistrationFailure> FilterNew(
        IReadOnlyList<HotkeyRegistrationFailure> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        lock (_sync)
        {
            _reportedBatchError = null;
            var fresh = new List<HotkeyRegistrationFailure>();
            var stillFailing = new HashSet<HotkeyAction>();
            foreach (var failure in failures)
            {
                stillFailing.Add(failure.Action);
                var key = (HotkeyParser.Normalize(failure.Hotkey), failure.Error);
                if (!_reported.TryGetValue(failure.Action, out var previous) || previous != key)
                {
                    _reported[failure.Action] = key;
                    fresh.Add(failure);
                }
            }

            foreach (var action in new List<HotkeyAction>(_reported.Keys))
            {
                if (!stillFailing.Contains(action))
                {
                    _reported.Remove(action);
                }
            }

            return fresh;
        }
    }

    /// <summary>
    /// True the first time a whole-batch registration error (exception text)
    /// is seen; a successful round (<see cref="FilterNew"/>) resets it.
    /// </summary>
    public bool ShouldReportBatchError(string error)
    {
        lock (_sync)
        {
            if (string.Equals(_reportedBatchError, error, StringComparison.Ordinal))
            {
                return false;
            }

            _reportedBatchError = error;
            return true;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _reported.Clear();
            _reportedBatchError = null;
        }
    }
}

/// <summary>
/// Registers process-wide Win32 hotkeys (one per <see cref="HotkeyAction"/>)
/// via a message-only <see cref="HwndSource"/>. Must be created / used on an
/// STA thread with a dispatcher (plugin UI thread).
/// </summary>
internal sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyIdBase = 0x534E49; // 'SNI'
    private const int WmHotkey = 0x0312;
    private static readonly IntPtr HwndMessage = new IntPtr(-3);

    private HwndSource? _source;
    private readonly Dictionary<HotkeyAction, Action> _handlers = new();
    private readonly Dictionary<HotkeyAction, string> _currentHotkeys = new();
    private bool _disposed;

    /// <summary>Successfully registered hotkeys by action (display strings).</summary>
    public IReadOnlyDictionary<HotkeyAction, string> CurrentHotkeys => _currentHotkeys;

    /// <summary>
    /// Unregisters every previous hotkey, then registers each non-empty
    /// binding. Registration is per-action: one failure (invalid format,
    /// duplicate within the set, or a combination another app already owns —
    /// which cannot be detected before this call) does not block the others.
    /// Returns the failures, empty when everything registered.
    /// </summary>
    public IReadOnlyList<HotkeyRegistrationFailure> TryRegisterAll(
        IReadOnlyDictionary<HotkeyAction, string> bindings,
        Func<HotkeyAction, Action> handlerFactory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(handlerFactory);

        UnregisterCore();
        var failures = new List<HotkeyRegistrationFailure>();

        // Intra-plugin conflicts are normally caught by settings validation;
        // guard again here so a hand-edited settings.json cannot make the
        // second RegisterHotKey fail with a misleading "in use" error.
        foreach (var error in HotkeyBindings.Validate(bindings))
        {
            failures.Add(new HotkeyRegistrationFailure(
                error.Action,
                bindings.TryGetValue(error.Action, out string? text) ? text : string.Empty,
                HotkeyBindings.Describe(error)));
        }

        var invalid = new HashSet<HotkeyAction>();
        foreach (var failure in failures)
        {
            invalid.Add(failure.Action);
        }

        foreach (var action in HotkeyBindings.All)
        {
            if (invalid.Contains(action)
                || !bindings.TryGetValue(action, out string? hotkey)
                || string.IsNullOrWhiteSpace(hotkey))
            {
                continue;
            }

            if (!HotkeyParser.TryParse(hotkey, out var modifiers, out var virtualKey, out var parseError))
            {
                // Unreachable after Validate, kept as a belt-and-braces guard.
                failures.Add(new HotkeyRegistrationFailure(
                    action, hotkey, parseError ?? Properties.Resources.settings_hotkey_invalid));
                continue;
            }

            EnsureSource();

            // MOD_NOREPEAT avoids key-repeat spam while held.
            var mods = modifiers | HotkeyParser.ModNoRepeat;
            if (!Win32.RegisterHotKey(_source!.Handle, HotkeyId(action), mods, virtualKey))
            {
                var code = Marshal.GetLastWin32Error();
                string error = $"RegisterHotKey failed (Win32 {code}). The combination may be in use by another app.";
                Log.Warn($"Snip global hotkey register failed for {action} '{hotkey}': {error}", typeof(GlobalHotkeyService));
                failures.Add(new HotkeyRegistrationFailure(action, HotkeyParser.Normalize(hotkey), error));
                continue;
            }

            _handlers[action] = handlerFactory(action);
            _currentHotkeys[action] = HotkeyParser.Normalize(hotkey);
            Log.Info($"Snip global hotkey registered: {action} = {_currentHotkeys[action]}", typeof(GlobalHotkeyService));
        }

        return failures;
    }

    public void Unregister()
    {
        if (_disposed)
        {
            return;
        }

        UnregisterCore();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        UnregisterCore();
        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }

        _disposed = true;
    }

    private static int HotkeyId(HotkeyAction action) => HotkeyIdBase + (int)action;

    private void EnsureSource()
    {
        if (_source != null)
        {
            return;
        }

        var parameters = new HwndSourceParameters("SnipGlobalHotkey")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    private void UnregisterCore()
    {
        if (_source != null)
        {
            foreach (var action in _currentHotkeys.Keys)
            {
                Win32.UnregisterHotKey(_source.Handle, HotkeyId(action));
            }
        }

        _handlers.Clear();
        _currentHotkeys.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int offset = wParam.ToInt32() - HotkeyIdBase;
            if (Enum.IsDefined(typeof(HotkeyAction), offset)
                && _handlers.TryGetValue((HotkeyAction)offset, out var handler))
            {
                handled = true;
                try
                {
                    handler.Invoke();
                }
                catch (Exception ex)
                {
                    Log.Exception($"Snip global hotkey handler failed: {ex.Message}", ex, typeof(GlobalHotkeyService));
                }
            }
        }

        return IntPtr.Zero;
    }
}
