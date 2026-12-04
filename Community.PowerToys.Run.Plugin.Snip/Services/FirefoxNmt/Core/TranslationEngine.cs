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
        _inferGate = new SemaphoreSlim(_maxConcurrentRuns, _maxConcurrentRuns);

        var opts = sessionOptions ?? new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        _session = new InferenceSession(paths.OnnxModelPath, opts);
        _hasCandidateInput = _session.InputMetadata.ContainsKey("candidate_ids");

        _srcTokenizer = SentencePieceTokenizer.Load(paths.SourceVocabPath);
        bool shared = string.Equals(paths.SourceVocabPath, paths.TargetVocabPath, StringComparison.OrdinalIgnoreCase);
        _dstTokenizer = shared ? _srcTokenizer : SentencePieceTokenizer.Load(paths.TargetVocabPath);

        if (_hasCandidateInput)
        {
            if (string.IsNullOrEmpty(paths.LexPath))
                throw new InvalidOperationException("Shortlist ONNX model requires a lexical shortlist (.lex) file.");
            _shortlist = LexicalShortlist.Load(paths.LexPath, _srcTokenizer, _dstTokenizer, shared);
        }
    }

    public Task<string> TranslateAsync(string text, bool isHtml = false, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return Task.FromResult(text);
        return isHtml
            ? TextProcessing.TranslateHtmlAsync(text, s => TranslateTextAsync(s, ct))
            : TranslateTextAsync(text, ct);
    }

    public async Task<string[]> TranslateBatchAsync(IReadOnlyList<string> texts, bool isHtml = false, CancellationToken ct = default)
    {
        if (texts.Count == 0) return [];
        if (_maxConcurrentRuns > 1 && texts.Count > 1)
        {
            var tasks = new Task<string>[texts.Count];
            for (int i = 0; i < texts.Count; i++)
                tasks[i] = TranslateAsync(texts[i], isHtml, ct);
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var results = new string[texts.Count];
        for (int i = 0; i < texts.Count; i++)
            results[i] = await TranslateAsync(texts[i], isHtml, ct).ConfigureAwait(false);
        return results;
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

    public void Dispose()
    {
        _session.Dispose();
        _inferGate.Dispose();
    }
}
