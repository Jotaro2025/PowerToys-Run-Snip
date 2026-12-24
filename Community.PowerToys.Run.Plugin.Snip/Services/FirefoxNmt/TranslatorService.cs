// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FirefoxNmt.Core;
using FirefoxNmt.Models;

namespace FirefoxNmt;

/// <summary>
/// High-level translation service supporting automatic Mozilla model download, caching, and English pivot translation.
///
/// Lifetime: callers hold a reference-counted lease on an engine for the whole
/// load + translate. <see cref="Dispose"/> only marks the service retired
/// (no new leases) and schedules asynchronous teardown; engines — including
/// ones still loading when disposal starts — are disposed only after every
/// lease has drained and every in-flight load has completed, never while a
/// native inference may still be running.
/// </summary>
public sealed class TranslatorService : IDisposable, IAsyncDisposable
{
    private readonly MozillaModelManager _modelManager;

    // Guarded by _lock. Each load carries its own cancellation source and
    // waiter count: the shared download/conversion runs while at least one
    // caller waits for it, and is cancelled when the last waiter leaves
    // (user cancel, timeout, dispose) instead of downloading to completion
    // with nobody listening.
    private readonly Dictionary<string, EngineLoad> _engines = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxConcurrentRuns;
    private readonly object _lock = new();
    private bool _disposed;
    private int _activeLeases;
    private TaskCompletionSource? _drainedTcs;
    private Task? _disposeTask;

    public MozillaModelManager ModelManager => _modelManager;

    public TranslatorService(
        string? modelDir = null,
        string? configDir = null,
        bool offline = false,
        HttpClient? httpClient = null,
        int maxConcurrentRuns = 0)
    {
        _modelManager = new MozillaModelManager(modelDir, configDir, offline, httpClient);
        _maxConcurrentRuns = maxConcurrentRuns > 0
            ? maxConcurrentRuns
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    }

    public async Task PrewarmPairAsync(string fromLang, string toLang, CancellationToken ct = default)
    {
        fromLang = NormalizeLang(fromLang);
        toLang = NormalizeLang(toLang);
        if (string.Equals(fromLang, toLang, StringComparison.OrdinalIgnoreCase))
            return;

        using var operationLease = AcquireLease();
        if (_modelManager.IsLanguagePairInstalled(fromLang, toLang))
        {
            using var lease = await GetOrLoadEngineAsync(fromLang, toLang, ct).ConfigureAwait(false);
        }
    }

    public async Task<string> TranslateAsync(
        string text,
        string fromLang,
        string toLang,
        bool isHtml = false,
        CancellationToken ct = default)
    {
        fromLang = NormalizeLang(fromLang);
        toLang = NormalizeLang(toLang);

        if (string.IsNullOrWhiteSpace(text) || string.Equals(fromLang, toLang, StringComparison.OrdinalIgnoreCase))
            return text;

        // Operation lease: teardown also waits for model-manager probes
        // (HasLanguagePairAsync), not just the engine lease below.
        using var operationLease = AcquireLease();
        if (await _modelManager.HasLanguagePairAsync(fromLang, toLang, ct))
        {
            using var lease = await GetOrLoadEngineAsync(fromLang, toLang, ct).ConfigureAwait(false);
            return await lease.Engine.TranslateAsync(text, isHtml, ct).ConfigureAwait(false);
        }

        // Pivot through English when a direct language pair is unavailable.
        const string pivot = "en";
        if (!string.Equals(fromLang, pivot, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(toLang, pivot, StringComparison.OrdinalIgnoreCase)
            && await _modelManager.HasLanguagePairAsync(fromLang, pivot, ct)
            && await _modelManager.HasLanguagePairAsync(pivot, toLang, ct))
        {
            string intermediate;
            using (var firstHop = await GetOrLoadEngineAsync(fromLang, pivot, ct).ConfigureAwait(false))
            {
                intermediate = await firstHop.Engine.TranslateAsync(text, isHtml, ct).ConfigureAwait(false);
            }

            using var secondHop = await GetOrLoadEngineAsync(pivot, toLang, ct).ConfigureAwait(false);
            return await secondHop.Engine.TranslateAsync(intermediate, isHtml, ct).ConfigureAwait(false);
        }

        throw new NotSupportedException($"No direct or English-pivot translation model found for '{fromLang}->{toLang}'.");
    }

    private async Task<EngineLease> GetOrLoadEngineAsync(string fromLang, string toLang, CancellationToken ct)
    {
        // Take the lease before touching _engines: disposal waits for the
        // lease count to drain, so an engine added/loaded under a lease is
        // always visible to teardown even if disposal starts mid-load.
        // allowRetired: callers already hold an operation lease, so an
        // in-flight pivot's second hop must not be rejected just because
        // disposal was requested after the operation started.
        var lease = AcquireLease(allowRetired: true);

        string key = $"{fromLang}_{toLang}";
        EngineLoad load;
        lock (_lock)
        {
            if (!_engines.TryGetValue(key, out load!)
                || (load.Cts.IsCancellationRequested && !load.Task.IsCompletedSuccessfully))
            {
                load = new EngineLoad();
                load.Task = Task.Run(() => LoadEngineCoreAsync(key, fromLang, toLang, load));
                _engines[key] = load;
            }

            load.Waiters++;
        }

        try
        {
            var engine = await load.Task.WaitAsync(ct).ConfigureAwait(false);
            lease.Engine = engine;
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        finally
        {
            bool cancelLoad = false;
            lock (_lock)
            {
                load.Waiters--;
                if (load.Waiters == 0 && !load.Task.IsCompleted)
                {
                    // Last waiter gone: stop the download/conversion
                    // instead of letting it run to completion unattended.
                    // Remove first so a new caller starts a fresh load
                    // rather than joining the cancelled one.
                    cancelLoad = true;
                    if (_engines.TryGetValue(key, out var current) && ReferenceEquals(current, load))
                    {
                        _engines.Remove(key);
                    }
                }
            }

            if (cancelLoad)
            {
                load.Cts.Cancel();
            }
        }
    }

    private async Task<TranslationEngine> LoadEngineCoreAsync(string key, string fromLang, string toLang, EngineLoad load)
    {
        try
        {
            var paths = await _modelManager.EnsureModelAsync(fromLang, toLang, load.Cts.Token).ConfigureAwait(false);
            int threadsPerRun = Math.Clamp(Environment.ProcessorCount / _maxConcurrentRuns, 1, 4);

            // SessionOptions is only needed while the InferenceSession is
            // constructed; dispose it here instead of leaking the native handle.
            using var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
            {
                GraphOptimizationLevel = Microsoft.ML.OnnxRuntime.GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = threadsPerRun,
                InterOpNumThreads = 1,
            };
            return new TranslationEngine(
                paths,
                targetLang: toLang,
                maxConcurrentRuns: _maxConcurrentRuns,
                sessionOptions: sessionOptions);
        }
        catch
        {
            // Remove only our own entry so a retry can load again; never evict
            // a newer entry that a concurrent retry may have installed.
            lock (_lock)
            {
                if (_engines.TryGetValue(key, out var current) && ReferenceEquals(current, load))
                {
                    _engines.Remove(key);
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Canonicalizes a language code to the registry's BCP-47 casing
    /// (<c>EN</c>/<c> en </c> → <c>en</c>, <c>pt-br</c> → <c>pt-BR</c>,
    /// <c>zh-hans</c> → <c>zh-Hans</c>) so record lookup and directory
    /// names agree regardless of how the caller spelled it. Null/blank
    /// becomes empty (no pair matches; callers report unsupported).
    /// </summary>
    internal static string NormalizeLang(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
            return string.Empty;

        string trimmed = lang.Trim();
        switch (trimmed.ToLowerInvariant())
        {
            case "zh" or "zh-cn" or "zh-sg" or "zh-hans" or "cmn" or "chinese":
                return "zh-Hans";
            case "zh-tw" or "zh-hk" or "zh-hant":
                return "zh-Hant";
        }

        string[] parts = trimmed.Split('-');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            parts[i] = i == 0
                ? part.ToLowerInvariant()
                : part.Length == 4 && part.All(char.IsAsciiLetter)
                    ? char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant() // script
                    : part.Length == 2 && part.All(char.IsAsciiLetter)
                        ? part.ToUpperInvariant() // region
                        : part.ToLowerInvariant();
        }

        return string.Join("-", parts);
    }

    /// <summary>
    /// Non-blocking: marks the service retired and schedules asynchronous
    /// teardown once all leases drain and in-flight engine loads complete.
    /// </summary>
    public void Dispose()
    {
        Community.PowerToys.Run.Plugin.Snip.SafeFireAndForget.Run(() => DisposeAsync().AsTask(), "TranslatorService.DisposeAsync", typeof(TranslatorService));
    }

    public ValueTask DisposeAsync()
    {
        EngineLoad[] loads;
        lock (_lock)
        {
            if (_disposeTask != null)
            {
                return new ValueTask(_disposeTask);
            }

            loads = _engines.Values.ToArray();

            _disposed = true;
            _drainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_activeLeases == 0)
            {
                _drainedTcs.TrySetResult();
            }

            _disposeTask = DisposeCoreAsync(_drainedTcs.Task);
        }

        // Retiring cancels in-flight model downloads/conversions right
        // away (outside the lock: cancellation callbacks may release
        // leases). Engines already loaded are untouched here; teardown
        // still waits for leases to drain before disposing them.
        foreach (var load in loads)
        {
            if (!load.Task.IsCompleted)
            {
                load.Cts.Cancel();
            }
        }

        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync(Task drained)
    {
        // Started under _lock; yield so no teardown runs synchronously there.
        await Task.Yield();

        await drained.ConfigureAwait(false);

        // Every lease has drained, so no new engine can appear. Loads that
        // were abandoned by a cancelled waiter may still be running: wait
        // for them and dispose whatever they produced instead of leaking the
        // session (the old code skipped non-completed entries entirely).
        EngineLoad[] loads;
        lock (_lock)
        {
            loads = _engines.Values.ToArray();
            _engines.Clear();
        }

        foreach (var entry in loads)
        {
            try
            {
                var engine = await entry.Task.ConfigureAwait(false);
                engine.Dispose();
            }
            catch
            {
                // Load failed; the exception was already observed by its
                // waiter (or is observed here). Nothing to release.
            }
        }

        _modelManager.Dispose();
    }

    private EngineLease AcquireLease(bool allowRetired = false)
    {
        lock (_lock)
        {
            if (!allowRetired)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
            }

            _activeLeases++;
        }

        return new EngineLease(this);
    }

    private void ReleaseLease()
    {
        lock (_lock)
        {
            _activeLeases--;
            if (_activeLeases == 0)
            {
                _drainedTcs?.TrySetResult();
            }
        }
    }

    private sealed class EngineLoad
    {
        public CancellationTokenSource Cts { get; } = new();

        public Task<TranslationEngine> Task { get; set; } = null!;

        // Guarded by the owner's _lock.
        public int Waiters { get; set; }
    }

    private sealed class EngineLease : IDisposable
    {
        private TranslatorService? _owner;

        public EngineLease(TranslatorService owner)
        {
            _owner = owner;
        }

        // Set once the engine load completes; null for operation-only leases.
        public TranslationEngine Engine { get; set; } = null!;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseLease();
        }
    }
}
