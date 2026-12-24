// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Lifecycle facade for the loopback translation API used by browser extensions.</summary>
public static class LocalTranslationApi
{
    private static readonly object Sync = new();

    private static LocalTranslationApiServer? _server;

    // Token minted by Apply when settings carry none yet. Cached so
    // repeated applies reuse it (instead of rotating the credential on
    // every apply) without mutating the caller's settings instance —
    // Main publishes settings as immutable snapshots, and writing the
    // token back into one broke that invariant. PersistToken stores it
    // in settings.json; once a later snapshot carries it explicitly,
    // the cache is dropped. Guarded by Sync.
    private static string? _generatedToken;
    private static LocalApiSettingsSnapshot? _snapshot;
    private static string? _serverSignature;
    private static Task _shutdownTask = Task.CompletedTask;

    // Set by Stop()/StopAsync() (plugin teardown), cleared only by the
    // authoritative Apply() (Init). Guarded by Sync, so a settings-window
    // or queued UpdateSettings apply racing Dispose is serialized either
    // strictly before the stop (and then stopped) or strictly after it
    // (and refused) — it can never resurrect the server past shutdown.
    private static bool _teardownStopped;

    /// <summary>
    /// Applies the current settings (starts, restarts or stops the
    /// loopback server). Authoritative: also clears the teardown stop, so
    /// only lifecycle code (Init) may call this; the settings window and
    /// UpdateSettings use <see cref="TryApplyUnlessStopped"/>.
    /// </summary>
    public static void Apply(SnipSettings settings)
    {
        lock (Sync)
        {
            _teardownStopped = false;
            ApplyLocked(settings);
        }
    }

    /// <summary>
    /// Applies settings unless the plugin has been torn down
    /// (<see cref="Stop"/>/<see cref="StopAsync"/> ran since the last
    /// authoritative <see cref="Apply"/>). Returns <c>false</c> when the
    /// apply was refused so a settings window that outlived Dispose, or a
    /// queued UpdateSettings delivered after it, cannot restart the
    /// loopback server past shutdown.
    /// </summary>
    internal static bool TryApplyUnlessStopped(SnipSettings settings)
    {
        lock (Sync)
        {
            if (_teardownStopped)
            {
                Log.Info(
                    "Snip local API apply skipped: plugin already torn down.",
                    typeof(LocalTranslationApi));
                return false;
            }

            ApplyLocked(settings);
            return true;
        }
    }

    private static void ApplyLocked(SnipSettings settings)
    {
        if (settings == null)
        {
            Volatile.Write(ref _snapshot, null);
            StopLocked();
            return;
        }

        // Clone first, then read only the clone: callers pass either a
        // published immutable snapshot or the settings window's mutable
        // draft, and every decision below must derive from one
        // consistent generation either way. Nothing here writes back
        // into the caller's instance.
        var clone = settings.Clone();

        // Snapshot even when disabling: requests already in flight keep
        // a consistent view while the listener drains.
        Volatile.Write(ref _snapshot, LocalApiSettingsSnapshot.From(clone));
        if (!clone.LocalApiEnabled)
        {
            StopLocked();
            return;
        }

        // Trim: a token pasted into the PowerToys settings page with
        // surrounding whitespace would otherwise be stored and compared
        // with the spaces, which no Authorization header can reproduce
        // (the header value is trimmed on receipt).
        string token = clone.LocalApiToken?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token) && clone.LocalApiTokenUndecryptable)
        {
            // Stored token cannot be decrypted on this machine/user. Do
            // not silently mint and persist a replacement over it (that
            // would break every configured client and destroy the stored
            // value if the settings later return to the original machine);
            // stay stopped until the user explicitly regenerates.
            Log.Warn(
                "Snip local API not started: stored token could not be decrypted; regenerate it in settings.",
                typeof(LocalTranslationApi));
            StopLocked();
            return;
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            _generatedToken = null;
        }
        else if (_generatedToken != null)
        {
            token = _generatedToken;

            // Retry persisting on every apply while settings still carry
            // no token: if the first write failed (settings file busy /
            // corrupt), the generated token would otherwise live only in
            // this process and rotate on restart, breaking clients. Once
            // a snapshot carries it, the branch above clears the cache.
            PersistToken(token);
        }
        else
        {
            token = GenerateToken();
            _generatedToken = token;
            PersistToken(token);
        }

        int port = clone.LocalApiPort is >= 1024 and <= 65535 ? clone.LocalApiPort : 17853;
        var origins = ParseOrigins(clone.LocalApiAllowedOrigins);
        string signature = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{port}|{token}|{string.Join("|", origins)}");

        if (_server != null
            && _server.IsRunning
            && string.Equals(_serverSignature, signature, StringComparison.Ordinal))
        {
            return;
        }

        StopLocked();
        FirefoxNmtTranslatorCache.ConfigureIdleUnload(clone.FirefoxNmtIdleUnloadMinutes);

        // Production limits sized for a single local user / browser
        // extension: 300 requests/min (each up to 200 texts / 20k chars)
        // is far above page-translation bursts, while 8 concurrent
        // inferences bound CPU/memory if the token leaks to a local
        // process. Connections stay above concurrency so keep-alive
        // clients are not starved by idle sockets.
        var server = new LocalTranslationApiServer(
            port,
            token,
            origins,
            TranslateWithLocalEngineAsync,
            TranslateWithMTranOptionsAsync,
            maxRequestsPerMinute: 300,
            maxConcurrentRequests: 8,
            maxConnections: 32);
        server.Start();
        _server = server;
        _serverSignature = signature;
    }

    /// <summary>Stops the loopback server (plugin teardown).</summary>
    public static void Stop()
    {
        try
        {
            StopAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            Log.Warn("Snip local API shutdown is waiting for native inference cleanup in the background.", typeof(LocalTranslationApi));
        }
    }

    /// <summary>Cancels the listener and waits for every retired server's active requests.</summary>
    public static Task StopAsync()
    {
        lock (Sync)
        {
            _teardownStopped = true;
            StopLocked();
            return _shutdownTask;
        }
    }

    /// <summary>Current server state for the settings window.</summary>
    public static LocalApiStatus GetStatus()
    {
        lock (Sync)
        {
            if (_server == null)
            {
                return new LocalApiStatus(false, false, 0, null);
            }

            return new LocalApiStatus(
                true,
                _server.IsRunning,
                _server.Port,
                _server.LastError,
                _server.TotalRequests,
                _server.TranslatedSegments,
                _server.StartedAtUtc);
        }
    }

    /// <summary>Generates a new random bearer token (48 lowercase hex characters).</summary>
    public static string GenerateToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    /// <summary>Current settings snapshot (tests / diagnostics).</summary>
    internal static LocalApiSettingsSnapshot? CurrentSnapshot => Volatile.Read(ref _snapshot);

    /// <summary>Splits the comma/semicolon separated origin allowlist.</summary>
    // A serialized Origin header never ends in '/'; an allowlist entry
    // pasted with one would never match, so trim trailing slashes.
    internal static IReadOnlyList<string> ParseOrigins(string value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(origin => origin.Length > 1 ? origin.TrimEnd('/') : origin)
                .Where(origin => origin.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private static void StopLocked()
    {
        var server = _server;
        _server = null;
        _serverSignature = null;
        if (server != null)
        {
            _shutdownTask = Task.WhenAll(_shutdownTask, server.StopAsync());
        }
    }

    private static void PersistToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        SafeFireAndForget.Run(
            () => Task.Run(() =>
            {
                try
                {
                    SnipSettingsPersister.Persist(
                    [
                        SnipSettingsPersister.OptionPatch.Text("LocalApiToken", SecretProtector.Protect(token)),
                    ]);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Snip local API token persist failed: {ex.Message}", typeof(LocalTranslationApi));
                }
            }),
            "LocalTranslationApi.PersistToken",
            typeof(LocalTranslationApi));
    }

    private static Task<IReadOnlyList<string>> TranslateWithLocalEngineAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        CancellationToken cancellationToken)
        => TranslateWithMTranOptionsAsync(texts, fromLanguage: null, targetLanguage, isHtml: false, cancellationToken);

    private static async Task<IReadOnlyList<string>> TranslateWithMTranOptionsAsync(
        IReadOnlyList<string> texts,
        string? fromLanguage,
        string targetLanguage,
        bool isHtml,
        CancellationToken cancellationToken)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot == null || snapshot.Provider != TranslatorProvider.FirefoxNmt)
        {
            throw new LocalApiUnavailableException(Properties.Resources.local_api_err_provider);
        }

        var translator = FirefoxNmtTranslatorCache.GetOrCreate(
            snapshot.FirefoxNmtModelDir,
            snapshot.FirefoxNmtSourceLanguage,
            snapshot.FirefoxNmtOfflineMode);

        string effectiveTarget = string.IsNullOrWhiteSpace(targetLanguage) ? snapshot.TargetLanguage : targetLanguage.Trim();
        return await translator
            .TranslateWithOptionsAsync(texts, fromLanguage, effectiveTarget, isHtml, progress: null, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}
