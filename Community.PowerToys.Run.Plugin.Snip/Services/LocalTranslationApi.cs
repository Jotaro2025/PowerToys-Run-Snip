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
    private static SnipSettings? _settings;
    private static string? _serverSignature;
    private static Task _shutdownTask = Task.CompletedTask;

    /// <summary>Applies the current settings (starts, restarts or stops the loopback server).</summary>
    public static void Apply(SnipSettings settings)
    {
        lock (Sync)
        {
            _settings = settings;
            if (settings == null || !settings.LocalApiEnabled)
            {
                StopLocked();
                return;
            }

            string token = settings.LocalApiToken;
            if (string.IsNullOrWhiteSpace(token))
            {
                token = GenerateToken();
                settings.LocalApiToken = token;
                PersistToken(token);
            }

            int port = settings.LocalApiPort is >= 1024 and <= 65535 ? settings.LocalApiPort : 17853;
            var origins = ParseOrigins(settings.LocalApiAllowedOrigins);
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
            FirefoxNmtTranslatorCache.ConfigureIdleUnload(settings.FirefoxNmtIdleUnloadMinutes);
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

    /// <summary>Splits the comma/semicolon separated origin allowlist.</summary>
    internal static IReadOnlyList<string> ParseOrigins(string value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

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

        _ = Task.Run(() =>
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
        });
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
        var settings = Volatile.Read(ref _settings);
        if (settings == null || settings.TranslatorProvider != TranslatorProvider.FirefoxNmt)
        {
            throw new LocalApiUnavailableException(Properties.Resources.local_api_err_provider);
        }

        var translator = FirefoxNmtTranslatorCache.GetOrCreate(
            settings.FirefoxNmtModelDir,
            settings.FirefoxNmtSourceLanguage,
            settings.FirefoxNmtOfflineMode);

        string effectiveTarget = string.IsNullOrWhiteSpace(targetLanguage) ? settings.TargetLanguage : targetLanguage.Trim();
        return await translator
            .TranslateWithOptionsAsync(texts, fromLanguage, effectiveTarget, isHtml, progress: null, cancellationToken)
            .ConfigureAwait(false);
    }
}
