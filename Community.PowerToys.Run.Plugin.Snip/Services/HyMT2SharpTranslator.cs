// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Sdcb.HyMT2Sharp.Backends;
using Sdcb.HyMT2Sharp.Model;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// In-process HyMT2Sharp translator. The GGUF is loaded lazily on first use and
/// guarded by a single-flight gate (the model is not thread-safe). Weights are
/// never bundled: the user points <see cref="SnipSettings.HyMtGgufPath"/> at a
/// local GGUF file. Prefer obtaining instances via
/// <see cref="HyMT2SharpTranslatorCache"/> so the ~multi-GB model is not reloaded
/// after every translation. Multiple OCR lines are batched into numbered prompts in
/// small chunks to cut Generate round-trips (no multi-segment API in HyMT2Sharp).
/// </summary>
public sealed class HyMT2SharpTranslator : ITranslator, IDisposable, IAsyncDisposable
{
    private readonly string _ggufPath;
    private readonly HyMtBackendKind _backendKind;
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private readonly object _loadLock = new object();
    private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
    private readonly CancellationToken _disposeToken;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private HunyuanDenseModel? _model;
    private volatile bool _forceCpuFallback;
    private volatile bool _disposed;
    private long _lastUsedUtcTicks = DateTime.UtcNow.Ticks;

    /// <summary>Raised once when the GGUF is about to be loaded (first inference).</summary>
    public event EventHandler? ModelLoading;

    public HyMT2SharpTranslator(string ggufPath, HyMtBackendKind backendKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ggufPath);
        _ggufPath = ggufPath;
        _backendKind = backendKind;
        _disposeToken = _disposeCts.Token;
    }

    /// <summary>True when another TranslateAsync call currently holds the single-flight gate.</summary>
    public bool IsBusy => _gate.CurrentCount == 0;

    /// <summary>UTC time the last <see cref="TranslateAsync"/> call finished (or construction time).</summary>
    public DateTime LastUsedUtc => new DateTime(Interlocked.Read(ref _lastUsedUtcTicks), DateTimeKind.Utc);

    /// <summary>
    /// Max time <see cref="Dispose"/> waits for an in-flight translation to observe
    /// cancellation. On timeout the model is released by that call when it finishes.
    /// </summary>
    internal static TimeSpan DisposeWaitTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Test hook: the single-flight gate (simulate an in-flight call).</summary>
    internal SemaphoreSlim GateForTests => _gate;

    public async Task<IReadOnlyList<string>> TranslateAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        IProgress<TranslatorProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            throw new TranslatorException(Properties.Resources.tr_err_no_language);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        // Dispose cancels in-flight inference so it can release the gate promptly.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeToken);
        cancellationToken = linked.Token;

        // Prefer a zero-timeout try so callers can show a busy hint before we queue.
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureModelLoaded();
            var results = new string[texts.Count];
            for (int i = 0; i < texts.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(texts[i]))
                {
                    results[i] = string.Empty;
                }
            }

            var work = TranslatorBatch.CollectNonEmpty(texts);
            if (work.Count == 0)
            {
                return results;
            }

            int completed = 0;
            void Report()
            {
                progress?.Report(new TranslatorProgress(completed, work.Count));
            }

            if (work.Count == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string rawReply = await GenerateAsync(
                    TranslatorPrompts.Build(targetLanguage, work[0].Text),
                    maxTokens: Math.Clamp(work[0].Text.Length * 4, 64, 512),
                    cancellationToken).ConfigureAwait(false);
                results[work[0].Index] = SanitizeTranslation(work[0].Text, rawReply);
                completed = 1;
                Report();
                return results;
            }

            int failedLines = 0;
            TranslatorException? firstFailure = null;
            var chunks = TranslatorBatch.Chunk(work, TranslatorBatch.HyMtMaxLines, TranslatorBatch.HyMtMaxChars);
            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lines = chunk.Select(c => c.Text).ToList();
                try
                {
                    var prompt = TranslatorBatch.BuildNumberedPrompt(targetLanguage, lines);
                    var reply = await GenerateAsync(
                        prompt,
                        maxTokens: Math.Clamp(lines.Sum(l => l.Length) * 4, 128, 1024),
                        cancellationToken).ConfigureAwait(false);

                    if (TranslatorBatch.TryParseNumberedReply(reply, lines.Count, out var parsed) && parsed != null)
                    {
                        for (int i = 0; i < chunk.Count; i++)
                        {
                            results[chunk[i].Index] = SanitizeTranslation(chunk[i].Text, parsed[i]);
                        }

                        completed += chunk.Count;
                        Report();
                        continue;
                    }

                    Log.Info(
                        $"Snip HyMT2Sharp batch parse failed for {lines.Count} lines; falling back to per-line.",
                        typeof(HyMT2SharpTranslator));
                }
                catch (TranslatorException)
                {
                    Log.Info(
                        $"Snip HyMT2Sharp batch chunk failed for {lines.Count} lines; falling back to per-line.",
                        typeof(HyMT2SharpTranslator));
                }

                foreach (var (index, text) in chunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        results[index] = await GenerateAsync(
                            TranslatorPrompts.Build(targetLanguage, text),
                            maxTokens: Math.Clamp(text.Length * 4, 64, 512),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (TranslatorException ex)
                    {
                        firstFailure ??= ex;
                        failedLines++;
                        results[index] = text;
                    }

                    completed++;
                    Report();
                }
            }

            if (failedLines >= work.Count && firstFailure != null)
            {
                throw firstFailure;
            }

            if (failedLines > 0)
            {
                TranslatorBatch.RecordPartialFallback(failedLines, work.Count);
            }

            return results;
        }
        finally
        {
            Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);

            _gate.Release();
        }
    }

    /// <summary>
    /// Starts loading the GGUF ahead of the first translation request so the
    /// model load can overlap OCR. Runs on the thread pool and never throws;
    /// a real translation request still surfaces load errors.
    /// </summary>
    public Task PrewarmAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            if (!_gate.Wait(0))
            {
                // A translation is already running or loading.
                return;
            }

            try
            {
                if (_disposed)
                {
                    return;
                }

                EnsureModelLoaded();
            }
            catch (Exception ex)
            {
                Log.Warn($"Snip HyMT2Sharp prewarm failed: {ex.Message}", typeof(HyMT2SharpTranslator));
            }
            finally
            {
                Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);
                _gate.Release();
            }
        });
    }

    private void EnsureModelLoaded()
    {
        if (_model != null)
        {
            return;
        }

        lock (_loadLock)
        {
            if (_model != null)
            {
                return;
            }

            if (!File.Exists(_ggufPath))
            {
                throw new TranslatorException($"{Properties.Resources.tr_err_gguf_missing} {_ggufPath}");
            }

            try
            {
                ModelLoading?.Invoke(this, EventArgs.Empty);
                HyMtBackendKind effective = _forceCpuFallback ? HyMtBackendKind.Cpu : _backendKind;
                IComputeBackend? backend;
                try
                {
                    backend = CreateBackend(effective);
                }
                catch (Exception ex) when (effective != HyMtBackendKind.Cpu)
                {
                    Log.Warn(
                        $"Snip HyMT2Sharp {effective} backend init failed ({ex.Message}); falling back to CPU.",
                        typeof(HyMT2SharpTranslator));
                    _forceCpuFallback = true;
                    backend = CreateBackend(HyMtBackendKind.Cpu);
                }

                _model = new HunyuanDenseModel(_ggufPath, backend: backend);
            }
            catch (TranslatorException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip HyMT2Sharp load failed: {ex.Message}", ex, typeof(HyMT2SharpTranslator));
                throw new TranslatorException($"{Properties.Resources.tr_err_hymt_load} {ex.Message}", ex);
            }
        }
    }

    private static IComputeBackend? CreateBackend(HyMtBackendKind kind)
    {
        // BackendFactory.Create() / Create("cpu"|"vulkan") — null means pure CPU.
        return kind switch
        {
            HyMtBackendKind.Cpu => BackendFactory.Create("cpu"),
            HyMtBackendKind.Vulkan => BackendFactory.Create("vulkan"),
            _ => BackendFactory.Create(),
        };
    }

    private async Task<string> GenerateAsync(string user, int maxTokens, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var pieces = new List<string>();
                await foreach (var piece in GenerateStreamAsync(_model!, user, maxTokens, cancellationToken).ConfigureAwait(false))
                {
                    pieces.Add(piece);
                }

                return string.Concat(pieces).Trim();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0 && ShouldFallbackToCpu(ex))
            {
                Log.Warn(
                    $"Snip HyMT2Sharp Vulkan inference failed ({ex.Message}); resetting model and retrying on CPU.",
                    typeof(HyMT2SharpTranslator));
                DisposeModel();
                _forceCpuFallback = true;
                EnsureModelLoaded();
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip HyMT2Sharp generate failed: {ex.Message}", ex, typeof(HyMT2SharpTranslator));
                throw new TranslatorException($"{Properties.Resources.tr_err_hymt_failed} {ex.Message}", ex);
            }
        }

        throw new TranslatorException(Properties.Resources.tr_err_hymt_failed);
    }

    private bool ShouldFallbackToCpu(Exception ex)
        => !_forceCpuFallback && _backendKind != HyMtBackendKind.Cpu && IsVulkanFailure(ex);

    /// <summary>
    /// Strips spurious trailing exclamation marks that small MT models often hallucinate
    /// on short UI labels or headings when the source text has no exclamation mark.
    /// </summary>
    internal static string SanitizeTranslation(string source, string translation)
    {
        if (string.IsNullOrWhiteSpace(translation))
        {
            return translation ?? string.Empty;
        }

        string trimmed = translation.Trim();
        string src = source?.TrimEnd() ?? string.Empty;
        bool sourceHasBang = src.EndsWith('!') || src.EndsWith('！');
        if (!sourceHasBang)
        {
            trimmed = trimmed.TrimEnd('!', '！').TrimEnd();
        }

        return trimmed;
    }

    internal static bool IsVulkanFailure(Exception ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur.Message.Contains("ErrorDeviceLost", StringComparison.OrdinalIgnoreCase)
                || cur.Message.Contains("vkQueueSubmit", StringComparison.OrdinalIgnoreCase)
                || cur.Message.Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async IAsyncEnumerable<string> GenerateStreamAsync(
        HunyuanDenseModel model,
        string user,
        int maxTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int[] prompt = model.Tokenizer.Encode(ChatTemplate.RenderHunyuanDense([new ChatMessage("user", user)]));
        float[] logits = model.Forward(model.AlignPrompt(prompt).Suffix);
        await Task.Yield();

        var generated = new List<int>();
        string visible = string.Empty;
        for (int i = 0; i < maxTokens; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int token = Sampler.ArgMax(logits);
            if (model.Tokenizer.IsStop(token))
            {
                yield break;
            }

            generated.Add(token);

            // A trailing U+FFFD is a UTF-8 sequence split across tokens; wait for the next token.
            string next = model.Tokenizer.DecodeVisible(generated).TrimEnd('\uFFFD');
            if (next.Length > visible.Length && next.StartsWith(visible, StringComparison.Ordinal))
            {
                yield return next[visible.Length..];
                visible = next;
            }

            logits = model.Forward([token]);
            await Task.Yield();
        }
    }

    public void Dispose()
    {
        try
        {
            DisposeAsync().AsTask().WaitAsync(DisposeWaitTimeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            Log.Warn(
                $"Snip HyMT2Sharp dispose: inference did not stop within {DisposeWaitTimeout.TotalSeconds:F0}s; deferring model release.",
                typeof(HyMT2SharpTranslator));
        }
    }

    /// <summary>Immediately retires the instance; model release runs outside the caller's thread.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_disposeTask == null)
            {
                _disposed = true;
                _disposeCts.Cancel();
                _disposeTask = Task.Run(DisposeCoreAsync);
            }

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Keep waiting asynchronously after a synchronous Dispose caller times out.
        // Both inference and prewarm release this gate before weights can be freed.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DisposeModel();
        }
        finally
        {
            _disposeCts.Dispose();
            _gate.Release();
        }
    }

    private void DisposeModel()
    {
        var model = Interlocked.Exchange(ref _model, null);
        model?.Dispose();
    }
}
