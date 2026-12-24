// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Total-pixel budget across all live pin windows. Each pin keeps its
/// full-resolution bitmap resident (plus a compositor copy), so pinning
/// many full-screen captures in a row could hold gigabytes in the host
/// process. Registering a pin that pushes the total over budget evicts the
/// oldest pins until it fits; a single pin larger than the budget is still
/// allowed alone (pinning a long scroll capture is a feature — it just
/// evicts everything else). Pure logic, unit-tested directly; the window
/// registry in PinImageWindow owns closing the evicted windows.
/// </summary>
internal sealed class PinPixelBudget
{
    /// <summary>
    /// 64 MP ≈ 256 MB of BGRA32 across all pins (about seven 4K pins).
    /// </summary>
    internal const long DefaultMaxTotalPixels = 64_000_000;

    private readonly object _lock = new();
    private readonly long _maxTotalPixels;
    private readonly List<long> _order = new();
    private readonly Dictionary<long, long> _pixelsById = new();
    private long _totalPixels;

    public PinPixelBudget(long maxTotalPixels = DefaultMaxTotalPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalPixels);
        _maxTotalPixels = maxTotalPixels;
    }

    public long TotalPixels
    {
        get
        {
            lock (_lock)
            {
                return _totalPixels;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _order.Count;
            }
        }
    }

    /// <summary>
    /// Registers a pin and returns the ids evicted to fit the budget
    /// (oldest first, never the pin just registered). Re-registering an id
    /// replaces its pixel count and makes it the newest.
    /// </summary>
    public IReadOnlyList<long> Register(long id, long pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixels);
        lock (_lock)
        {
            if (_pixelsById.ContainsKey(id))
            {
                _order.Remove(id);
            }

            _pixelsById[id] = pixels;
            _order.Add(id);

            // Recompute saturating sum instead of subtracting from a saturated
            // total (which would drift below long.MaxValue or underflow).
            RecomputeTotalPixelsLocked();

            var evicted = new List<long>();
            while (_totalPixels > _maxTotalPixels && _order.Count > 1)
            {
                long oldest = _order[0];
                if (oldest == id)
                {
                    break;
                }

                _order.RemoveAt(0);
                _pixelsById.Remove(oldest);
                RecomputeTotalPixelsLocked();
                evicted.Add(oldest);
            }

            return evicted;
        }
    }

    /// <summary>Removes a pin (window closed); unknown ids are ignored.</summary>
    public void Unregister(long id)
    {
        lock (_lock)
        {
            if (_pixelsById.Remove(id))
            {
                _order.Remove(id);
                RecomputeTotalPixelsLocked();
            }
        }
    }

    private void RecomputeTotalPixelsLocked()
    {
        long total = 0;
        foreach (long value in _pixelsById.Values)
        {
            total = value > long.MaxValue - total ? long.MaxValue : total + value;
        }

        _totalPixels = total;
    }
}
