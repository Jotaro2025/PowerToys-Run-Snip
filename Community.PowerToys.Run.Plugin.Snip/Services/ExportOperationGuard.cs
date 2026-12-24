// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Threading;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Single-flight guard for one export operation (confirm / copy / save, and
/// the build+encode step behind OCR / translate / pin) that spans the whole
/// operation, not just the encode: while an operation holds the guard no
/// second export can start, and <see cref="Invalidate"/> (Esc / window close)
/// cancels its token and makes its generation stale so a late completion can
/// no longer write the clipboard, write a file, or overwrite the session
/// result. The guard stays busy until the owner calls <see cref="End"/>, even
/// after invalidation, so a cancelled operation finishing late cannot race a
/// new one. Pure logic (no WPF), unit-tested directly.
/// </summary>
internal sealed class ExportOperationGuard : IDisposable
{
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private int _generation;
    private int _activeGeneration;
    private bool _disposed;

    /// <summary>True while an operation holds the guard (including after invalidation, until it ends).</summary>
    public bool IsBusy
    {
        get
        {
            lock (_lock)
            {
                return _cts != null;
            }
        }
    }

    /// <summary>
    /// Starts an operation when none is in flight. The returned generation
    /// identifies it for <see cref="IsCurrent"/>, <see cref="Token"/> and
    /// <see cref="End"/>.
    /// </summary>
    public bool TryBegin(out int generation)
    {
        lock (_lock)
        {
            if (_cts != null || _disposed)
            {
                generation = 0;
                return false;
            }

            _cts = new CancellationTokenSource();
            _activeGeneration = ++_generation;
            generation = _activeGeneration;
            return true;
        }
    }

    /// <summary>
    /// True only while <paramref name="generation"/> is the live operation:
    /// false after <see cref="Invalidate"/> (cancel/close) and after
    /// <see cref="End"/>. Side effects (clipboard, file, result) must check
    /// this immediately before applying.
    /// </summary>
    public bool IsCurrent(int generation)
    {
        lock (_lock)
        {
            return _cts != null
                && generation == _activeGeneration
                && generation == _generation
                && !_cts.IsCancellationRequested;
        }
    }

    /// <summary>
    /// Cancellation token for the operation; an already-cancelled token for a
    /// stale generation so awaited work aborts instead of completing late.
    /// </summary>
    public CancellationToken Token(int generation)
    {
        lock (_lock)
        {
            return IsCurrentLocked(generation)
                ? _cts!.Token
                : new CancellationToken(canceled: true);
        }
    }

    /// <summary>
    /// Cancels the in-flight operation (Esc / close) without freeing the
    /// guard: the owner still has to <see cref="End"/> it when it unwinds.
    /// No-op when nothing is in flight.
    /// </summary>
    public void Invalidate()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (_cts == null)
            {
                return;
            }

            _generation++;
            cts = _cts;
        }

        // Cancel outside the lock: token callbacks run synchronously.
        cts.Cancel();
    }

    /// <summary>Releases the guard; only the owning generation can end it.</summary>
    public void End(int generation)
    {
        CancellationTokenSource? cts = null;
        lock (_lock)
        {
            if (_cts != null && generation == _activeGeneration)
            {
                cts = _cts;
                _cts = null;
                _activeGeneration = 0;
            }
        }

        cts?.Dispose();
    }

    /// <summary>Cancels and releases any in-flight operation.</summary>
    public void Dispose()
    {
        Invalidate();
        CancellationTokenSource? cts;
        lock (_lock)
        {
            // A disposed guard must not start a new operation (window
            // closed): TryBegin checks this flag.
            _disposed = true;
            cts = _cts;
            _cts = null;
            _activeGeneration = 0;
        }

        cts?.Dispose();
    }

    private bool IsCurrentLocked(int generation)
        => _cts != null
            && generation == _activeGeneration
            && generation == _generation
            && !_cts.IsCancellationRequested;
}
