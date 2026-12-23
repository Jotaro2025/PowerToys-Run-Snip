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
