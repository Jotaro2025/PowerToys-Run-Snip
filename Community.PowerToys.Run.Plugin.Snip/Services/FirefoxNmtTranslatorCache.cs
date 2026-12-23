// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Process-wide cache for <see cref="FirefoxNmtTranslator"/> so loaded ONNX sessions
/// are reused across translations and freed after idle timeout or on plugin shutdown.
/// </summary>
public static class FirefoxNmtTranslatorCache
{
    private static readonly object Sync = new();
    private static FirefoxNmtTranslator? _instance;
    private static string? _modelDir;
    private static string? _sourceLanguage;
    private static bool _offline;
    private static TimeSpan _idleTimeout = TimeSpan.FromMinutes(DefaultIdleUnloadMinutes);
    private static DateTime _lastTouchUtc = DateTime.UtcNow;
    private static Timer? _idleTimer;

    /// <summary>Default idle minutes before cached ONNX sessions are unloaded (0 = never).</summary>
    public const int DefaultIdleUnloadMinutes = 10;

    /// <summary>Upper bound accepted by <see cref="ConfigureIdleUnload(int)"/>.</summary>
    public const int MaxIdleUnloadMinutes = 240;

    /// <summary>Current idle timeout; <see cref="TimeSpan.Zero"/> means auto-unload is off.</summary>
    public static TimeSpan IdleTimeout
    {
        get
        {
            lock (Sync)
            {
                return _idleTimeout;
            }
        }
    }

    /// <summary>Sets idle auto-unload in minutes (0 = off, clamped to 0–<see cref="MaxIdleUnloadMinutes"/>).</summary>
    public static void ConfigureIdleUnload(int minutes)
    {
        int m = Math.Clamp(minutes, 0, MaxIdleUnloadMinutes);
        ConfigureIdleUnload(m == 0 ? TimeSpan.Zero : TimeSpan.FromMinutes(m));
    }

    internal static void ConfigureIdleUnload(TimeSpan timeout)
    {
        lock (Sync)
        {
            _idleTimeout = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
            RescheduleUnlocked(_idleTimeout);
        }
    }

    public static FirefoxNmtTranslator GetOrCreate(string? modelDir, string sourceLanguage, bool offline)
    {
        string resolvedDir = FirefoxNmtTranslator.ResolveModelDir(modelDir);
        string normalizedSource = string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage.Trim();

        FirefoxNmtTranslator? retired = null;
        FirefoxNmtTranslator current;
        lock (Sync)
        {
            if (_instance != null
                && string.Equals(_modelDir, resolvedDir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_sourceLanguage, normalizedSource, StringComparison.OrdinalIgnoreCase)
                && _offline == offline)
            {
                _lastTouchUtc = DateTime.UtcNow;
                RescheduleUnlocked(_idleTimeout);
                return _instance;
            }

            retired = DetachUnlocked();
            _instance = new FirefoxNmtTranslator(resolvedDir, normalizedSource, offline);
            _modelDir = resolvedDir;
            _sourceLanguage = normalizedSource;
            _offline = offline;
            _lastTouchUtc = DateTime.UtcNow;
            RescheduleUnlocked(_idleTimeout);
            current = _instance;
        }

        DisposeRetired(retired);
        return current;
    }

    /// <summary>Releases any cached <see cref="FirefoxNmtTranslator"/> synchronously.</summary>
    public static void Unload()
    {
        FirefoxNmtTranslator? retired;
        lock (Sync)
        {
            retired = DetachUnlocked();
        }

        DisposeRetired(retired);
    }

    /// <summary>Releases any cached <see cref="FirefoxNmtTranslator"/> asynchronously.</summary>
    public static async Task UnloadAsync()
    {
        FirefoxNmtTranslator? retired;
        lock (Sync)
        {
            retired = DetachUnlocked();
        }

        if (retired == null)
        {
            return;
        }

        try
        {
            await retired.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip FirefoxNmt release failed: {ex.Message}", ex, typeof(FirefoxNmtTranslatorCache));
        }
    }

    private static FirefoxNmtTranslator? DetachUnlocked()
    {
        var retired = _instance;
        _instance = null;
        _modelDir = null;
        _sourceLanguage = null;
        _offline = false;
        _idleTimer?.Dispose();
        _idleTimer = null;
        return retired;
    }

    private static void RescheduleUnlocked(TimeSpan delay)
    {
        if (_instance == null || _idleTimeout <= TimeSpan.Zero)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            return;
        }

        _idleTimer ??= new Timer(OnIdleTimer, null, Timeout.Infinite, Timeout.Infinite);
        _idleTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private static void OnIdleTimer(object? state)
    {
        try
        {
            FirefoxNmtTranslator? retired = null;
            lock (Sync)
            {
                if (_instance == null || _idleTimeout <= TimeSpan.Zero)
                {
                    return;
                }

                if (_instance.IsBusy)
                {
                    _lastTouchUtc = DateTime.UtcNow;
                    RescheduleUnlocked(_idleTimeout);
                    return;
                }

                DateTime last = _instance.LastUsedUtc > _lastTouchUtc ? _instance.LastUsedUtc : _lastTouchUtc;
                TimeSpan idle = DateTime.UtcNow - last;
                if (idle < _idleTimeout)
                {
                    RescheduleUnlocked(_idleTimeout - idle);
                    return;
                }

                Log.Info($"Snip FirefoxNmt idle {idle.TotalMinutes:F1} min — unloading cached models.", typeof(FirefoxNmtTranslatorCache));
                retired = DetachUnlocked();
            }

            DisposeRetired(retired);
        }
        catch (Exception ex)
        {
            try
            {
                Log.Exception($"Snip FirefoxNmt idle unload failed: {ex.Message}", ex, typeof(FirefoxNmtTranslatorCache));
            }
            catch
            {
                // Timer thread: logging failure must not kill the host.
            }
        }
    }

    private static void DisposeRetired(FirefoxNmtTranslator? retired)
    {
        if (retired == null)
        {
            return;
        }

        try
        {
            retired.Dispose();
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip FirefoxNmt release failed: {ex.Message}", ex, typeof(FirefoxNmtTranslatorCache));
        }
    }
}
