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
using System.Collections.Concurrent;
using FirefoxNmt.Core;
using FirefoxNmt.Models;

namespace FirefoxNmt;

/// <summary>
/// High-level translation service supporting automatic Mozilla model download, caching, and English pivot translation.
/// </summary>
public sealed class TranslatorService : IDisposable
{
    private readonly MozillaModelManager _modelManager;
    private readonly ConcurrentDictionary<string, Lazy<Task<TranslationEngine>>> _engines = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxConcurrentRuns;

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

        if (_modelManager.IsLanguagePairInstalled(fromLang, toLang))
        {
            await GetOrLoadEngineAsync(fromLang, toLang, ct).ConfigureAwait(false);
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

        if (await _modelManager.HasLanguagePairAsync(fromLang, toLang, ct))
        {
            var engine = await GetOrLoadEngineAsync(fromLang, toLang, ct);
            return await engine.TranslateAsync(text, isHtml, ct);
        }

        // Pivot through English when a direct language pair is unavailable.
        const string pivot = "en";
        if (!string.Equals(fromLang, pivot, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(toLang, pivot, StringComparison.OrdinalIgnoreCase)
            && await _modelManager.HasLanguagePairAsync(fromLang, pivot, ct)
            && await _modelManager.HasLanguagePairAsync(pivot, toLang, ct))
        {
            var firstHop = await GetOrLoadEngineAsync(fromLang, pivot, ct);
            string intermediate = await firstHop.TranslateAsync(text, isHtml, ct);

            var secondHop = await GetOrLoadEngineAsync(pivot, toLang, ct);
            return await secondHop.TranslateAsync(intermediate, isHtml, ct);
        }

        throw new NotSupportedException($"No direct or English-pivot translation model found for '{fromLang}->{toLang}'.");
    }

    private async Task<TranslationEngine> GetOrLoadEngineAsync(string fromLang, string toLang, CancellationToken ct)
    {
        string key = $"{fromLang}_{toLang}";
        var lazy = _engines.GetOrAdd(key, _ => new Lazy<Task<TranslationEngine>>(
            () => LoadEngineCoreAsync(key, fromLang, toLang),
            LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<TranslationEngine> LoadEngineCoreAsync(string key, string fromLang, string toLang)
    {
        try
        {
            var paths = await _modelManager.EnsureModelAsync(fromLang, toLang, CancellationToken.None).ConfigureAwait(false);
            int threadsPerRun = Math.Clamp(Environment.ProcessorCount / _maxConcurrentRuns, 1, 4);
            var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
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
            _engines.TryRemove(key, out _);
            throw;
        }
    }

    private static string NormalizeLang(string lang) => lang.ToLowerInvariant() switch
    {
        "zh" or "zh-cn" or "zh-sg" or "zh-hans" or "cmn" or "chinese" => "zh-Hans",
        "zh-tw" or "zh-hk" or "zh-hant" => "zh-Hant",
        _ => lang
    };

    public void Dispose()
    {
        foreach (var entry in _engines.Values)
        {
            if (entry.IsValueCreated && entry.Value.IsCompletedSuccessfully)
                entry.Value.Result.Dispose();
        }
        _engines.Clear();
        _modelManager.Dispose();
    }
}
