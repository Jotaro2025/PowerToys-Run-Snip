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
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using FirefoxNmt.Models;

namespace FirefoxNmt.Core;

public sealed class GenerationLimitException() : Exception("Translation exceeded generation limit.");

public sealed class TranslationEngine : IDisposable
{
    private const int MaxRecoveryDepth = 6;
    private const int MaxRecoveryAttempts = 64;
    private const int DefaultTokenLimit = 128;
    private const int MaxCacheEntries = 4096;

    private readonly InferenceSession _session;
    private readonly SentencePieceTokenizer _srcTokenizer;
    private readonly SentencePieceTokenizer _dstTokenizer;
    private readonly LexicalShortlist? _shortlist;
    private readonly string? _targetLang;
    private readonly int _tokenLimit;
    private readonly int _maxConcurrentRuns;
    private readonly SemaphoreSlim _inferGate;
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _cacheOrder = new();
    private readonly bool _hasCandidateInput;
    private readonly object _lock = new();
    private int _activeRuns;
    private bool _disposeRequested;
    private bool _resourcesDisposed;

    // sessionOptions is caller-owned: only used while the InferenceSession is
    // constructed, so the caller may dispose it as soon as this constructor
    // returns. When null, the engine creates (and disposes) its own.
    public TranslationEngine(
        ModelPaths paths,
        string? targetLang = null,
        int maxConcurrentRuns = 1,
        int tokenLimit = DefaultTokenLimit,
        SessionOptions? sessionOptions = null)
    {
        _targetLang = targetLang;
        _tokenLimit = tokenLimit;
        _maxConcurrentRuns = Math.Max(1, maxConcurrentRuns);

        var gate = new SemaphoreSlim(_maxConcurrentRuns, _maxConcurrentRuns);
        bool ownsOptions = sessionOptions == null;
        var opts = sessionOptions ?? new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };

        InferenceSession? session = null;
        SentencePieceTokenizer? srcTokenizer = null;
        SentencePieceTokenizer? dstTokenizer = null;
        LexicalShortlist? shortlist = null;
        bool hasCandidateInput = false;
        try
        {
            session = new InferenceSession(paths.OnnxModelPath, opts);
            hasCandidateInput = session.InputMetadata.ContainsKey("candidate_ids");

            srcTokenizer = SentencePieceTokenizer.Load(paths.SourceVocabPath);
            bool shared = string.Equals(paths.SourceVocabPath, paths.TargetVocabPath, StringComparison.OrdinalIgnoreCase);
            dstTokenizer = shared ? srcTokenizer : SentencePieceTokenizer.Load(paths.TargetVocabPath);

            if (hasCandidateInput)
            {
                if (string.IsNullOrEmpty(paths.LexPath))
                    throw new InvalidOperationException("Shortlist ONNX model requires a lexical shortlist (.lex) file.");
                shortlist = LexicalShortlist.Load(paths.LexPath, srcTokenizer, dstTokenizer, shared);
            }
        }
        catch
        {
            // Construction failed part-way (bad vocab, missing .lex, ...):
            // release the native session and gate instead of leaking them
            // until process exit / finalization.
            session?.Dispose();
            gate.Dispose();
            throw;
        }
        finally
        {
            if (ownsOptions)
            {
                opts.Dispose();
            }
        }

        _inferGate = gate;
        _session = session!;
        _hasCandidateInput = hasCandidateInput;
        _srcTokenizer = srcTokenizer!;
        _dstTokenizer = dstTokenizer!;
        _shortlist = shortlist;
    }

    public async Task<string> TranslateAsync(string text, bool isHtml = false, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return text;

        AcquireRun();
        try
        {
            return await TranslateCoreAsync(text, isHtml, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseRun();
        }
    }

    // Caller must already hold a run lease (see TranslateAsync /
    // TranslateBatchAsync); batch items use this directly so a Dispose
    // during the batch retires the engine without rejecting later items.
    private async Task<string> TranslateCoreAsync(string text, bool isHtml, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return text;

        return isHtml
            ? await TextProcessing.TranslateHtmlAsync(text, s => TranslateTextAsync(s, ct)).ConfigureAwait(false)
            : await TranslateTextAsync(text, ct).ConfigureAwait(false);
    }

    public async Task<string[]> TranslateBatchAsync(IReadOnlyList<string> texts, bool isHtml = false, CancellationToken ct = default)
    {
        if (texts.Count == 0) return [];

        // Outer lease so a Dispose during the batch retires the engine
        // instead of rejecting the remaining items / tearing down mid-batch.
        AcquireRun();
        try
        {
            if (_maxConcurrentRuns > 1 && texts.Count > 1)
            {
                var tasks = new Task<string>[texts.Count];
                for (int i = 0; i < texts.Count; i++)
                    tasks[i] = TranslateCoreAsync(texts[i], isHtml, ct);
                return await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            var results = new string[texts.Count];
            for (int i = 0; i < texts.Count; i++)
                results[i] = await TranslateCoreAsync(texts[i], isHtml, ct).ConfigureAwait(false);
            return results;
        }
        finally
        {
            ReleaseRun();
        }
    }

    private async Task<string> TranslateTextAsync(string text, CancellationToken ct)
    {
        if (!TextProcessing.HasProtectedTokens(text))
            return await TranslatePlainAsync(text, allowRecovery: true, ct: ct);

        string[] parts = TextProcessing.SplitProtected(text);
        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            if ((i & 1) == 1)
                sb.Append(parts[i]);
            else
                sb.Append(await TranslatePlainAsync(parts[i], allowRecovery: true, ct: ct));
        }
        return sb.ToString();
    }

    private async Task<string> TranslatePlainAsync(
        string text,
        bool allowRecovery,
        int recoveryDepth = 0,
        int remainingAttempts = MaxRecoveryAttempts,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!TextProcessing.IsTranslatable(text)) return text;

        var split = TextProcessing.SplitOuterWhitespace(text);
        if (split is null) return text;
        var (before, content, after) = split.Value;

        if (_cache.TryGetValue(content, out string? cached))
            return before + cached + after;

        int[] encoded = _srcTokenizer.Encode(content);
        if (encoded.Length + 1 > _tokenLimit)
        {
            string[] sentences = TextProcessing.SplitSentences(content);
            if (sentences.Length > 1)
            {
                var parts = new string[sentences.Length];
                for (int i = 0; i < sentences.Length; i++)
                    parts[i] = await TranslatePlainAsync(sentences[i], allowRecovery, recoveryDepth, remainingAttempts, ct);

                string joined = JoinFragments(parts);
                CachePut(content, joined);
                return before + joined + after;
            }
        }

        var inputIds = new long[encoded.Length + 1];
        for (int i = 0; i < encoded.Length; i++) inputIds[i] = encoded[i];
        inputIds[^1] = _srcTokenizer.EosId;

        try
        {
            int[] outTokens = await InferIdsAsync(inputIds, requireEos: allowRecovery, ct);
            string translated = _dstTokenizer.Decode(outTokens);
            CachePut(content, translated);
            return before + translated + after;
        }
        catch (GenerationLimitException) when (allowRecovery && recoveryDepth < MaxRecoveryDepth && remainingAttempts > 0)
        {
            var recovered = TextProcessing.SplitForRecovery(content);
            if (recovered is null) throw;

            string left = await TranslatePlainAsync(recovered.Value.Left, allowRecovery: true, recoveryDepth + 1, remainingAttempts - 1, ct);
            string right = await TranslatePlainAsync(recovered.Value.Right, allowRecovery: true, recoveryDepth + 1, remainingAttempts - 2, ct);
            string combined = JoinFragments([left, right]);
            CachePut(content, combined);
            return before + combined + after;
        }
    }

    private string JoinFragments(string[] fragments)
    {
        if (fragments.Length == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(fragments[0]);
        for (int i = 1; i < fragments.Length; i++)
        {
            if (sb.Length > 0 && TextProcessing.NeedsSpaceBetween(sb[^1], fragments[i], _targetLang))
                sb.Append(' ');
            sb.Append(fragments[i]);
        }
        return sb.ToString();
    }

    private async Task<int[]> InferIdsAsync(long[] inputIds, bool requireEos, CancellationToken ct)
    {
        await _inferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var feeds = new List<NamedOnnxValue>(3)
                {
                    NamedOnnxValue.CreateFromTensor("X", new DenseTensor<long>(inputIds, [inputIds.Length])),
                    NamedOnnxValue.CreateFromTensor("eos_id", new DenseTensor<long>(new long[] { _dstTokenizer.EosId }, [1])),
                };

                if (_hasCandidateInput && _shortlist is not null)
                {
                    long[] candidates = _shortlist.Candidates(inputIds);
                    feeds.Add(NamedOnnxValue.CreateFromTensor("candidate_ids", new DenseTensor<long>(candidates, [candidates.Length])));
                }

                using var results = _session.Run(feeds);
                var y = results.First(r => r.Name == "Y").AsTensor<long>();
                return ExtractOutputTokens(y, inputIds.Length, _dstTokenizer.VocabSize, _dstTokenizer.EosId, requireEos);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _inferGate.Release();
        }
    }

    internal static int[] ExtractOutputTokens(Tensor<long> raw, int inputLength, int dstVocabSize, int eosId, bool requireEos)
    {
        int len = (int)raw.Length;
        if (len < 1 || len > 1 + 3 * inputLength)
            throw new InvalidDataException($"Invalid translation output length: {len}");

        int end = -1;
        var buffer = new int[len];
        int idx = 0;
        foreach (long token in raw)
        {
            if (token < 0 || token >= dstVocabSize)
                throw new InvalidDataException($"Out-of-range output token: {token}");
            if (end < 0 && token == eosId)
                end = idx;
            buffer[idx++] = (int)token;
        }

        if (end < 0 && requireEos)
            throw new GenerationLimitException();

        int actualLen = end < 0 ? len : end;
        return buffer[..actualLen];
    }

    private void CachePut(string key, string value)
    {
        if (_cache.TryAdd(key, value))
        {
            _cacheOrder.Enqueue(key);
            while (_cache.Count > MaxCacheEntries && _cacheOrder.TryDequeue(out string? oldest))
                _cache.TryRemove(oldest, out _);
        }
        else
        {
            _cache[key] = value;
        }
    }

    /// <summary>
    /// Marks the engine retired: new runs are rejected, but the native
    /// session and inference gate are only disposed once every in-flight
    /// run has drained. Disposing them under a running
    /// <see cref="InferenceSession.Run"/> can crash the host process, and
    /// disposing the gate under a waiter makes its Release throw.
    /// </summary>
    public void Dispose()
    {
        bool disposeNow;
        lock (_lock)
        {
            _disposeRequested = true;
            disposeNow = _activeRuns == 0 && !_resourcesDisposed;
            if (disposeNow)
            {
                _resourcesDisposed = true;
            }
        }

        if (disposeNow)
        {
            DisposeResources();
        }
    }

    private void AcquireRun()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            _activeRuns++;
        }
    }

    private void ReleaseRun()
    {
        bool disposeNow;
        lock (_lock)
        {
            _activeRuns--;
            disposeNow = _activeRuns == 0 && _disposeRequested && !_resourcesDisposed;
            if (disposeNow)
            {
                _resourcesDisposed = true;
            }
        }

        if (disposeNow)
        {
            DisposeResources();
        }
    }

    private void DisposeResources()
    {
        try
        {
            _session.Dispose();
        }
        finally
        {
            _inferGate.Dispose();
        }
    }
}
