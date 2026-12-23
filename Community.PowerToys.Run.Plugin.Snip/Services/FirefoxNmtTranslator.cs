// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FirefoxNmt;
using FirefoxNmt.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// In-process Mozilla Firefox NMT (Bergamot / Marian ONNX) translator.
/// Uses <see cref="TranslatorService"/> with automatic model download, SHA-256
/// verification, Marian-to-ONNX conversion, and English pivot translation.
/// </summary>
public sealed partial class FirefoxNmtTranslator : ITranslator, IDisposable, IAsyncDisposable
{
    private static readonly Regex Bcp47CodeRegex = CreateBcp47CodeRegex();

    private readonly string _modelDir;
    private readonly string _sourceLanguage;
    private readonly bool _offline;
    private readonly TranslatorService _service;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private TaskCompletionSource? _drainedTcs;
    private volatile bool _disposed;
    private int _activeCalls;
    private long _lastUsedUtcTicks = DateTime.UtcNow.Ticks;

    /// <summary>Raised when a model is about to be downloaded or loaded into memory.</summary>
    public event EventHandler? ModelLoading;

    public FirefoxNmtTranslator(string? modelDir = null, string sourceLanguage = "auto", bool offline = false)
    {
        _modelDir = ResolveModelDir(modelDir);
        _sourceLanguage = string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage.Trim();
        _offline = offline;
        string configDir = Path.Combine(Path.GetDirectoryName(_modelDir) ?? _modelDir, "config");
        _service = new TranslatorService(modelDir: _modelDir, configDir: configDir, offline: _offline);
    }

    /// <summary>True when one or more translations or prewarms are currently in flight.</summary>
    public bool IsBusy => Volatile.Read(ref _activeCalls) > 0;

    /// <summary>UTC time the last <see cref="TranslateAsync"/> call finished (or construction time).</summary>
    public DateTime LastUsedUtc => new(Interlocked.Read(ref _lastUsedUtcTicks), DateTimeKind.Utc);

    /// <summary>Resolved model cache directory.</summary>
    public string ModelDirectory => _modelDir;

    /// <summary>Resolves the effective model directory (defaults to <c>%LocalAppData%\firefoxnmt\models</c>).</summary>
    public static string ResolveModelDir(string? configuredDir)
        => string.IsNullOrWhiteSpace(configuredDir)
            ? MozillaModelManager.DefaultModelDirectory
            : configuredDir.Trim();

    /// <summary>
    /// Prewarms the cached ONNX session for the likely language pair in the background
    /// when the model is already installed locally.
    /// </summary>
    public async Task PrewarmAsync(string targetLanguage, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(targetLanguage))
        {
            return;
        }

        string toLang;
        try
        {
            toLang = ResolveLanguageCode(targetLanguage);
        }
        catch (TranslatorException)
        {
            return;
        }

        string fromLang = string.Equals(_sourceLanguage, "auto", StringComparison.OrdinalIgnoreCase)
            ? (string.Equals(toLang, "en", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : "en")
            : NormalizeSourceLanguage(_sourceLanguage);

        if (string.Equals(fromLang, toLang, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!_service.ModelManager.IsLanguagePairInstalled(fromLang, toLang))
        {
            return;
        }

        // Lease first (atomically with the disposed/idle check) so Dispose can
        // never observe zero active calls while this prewarm is starting.
        if (!TryAcquireLease(onlyIfIdle: true))
        {
            return;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            await _service.PrewarmPairAsync(fromLang, toLang, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip FirefoxNmt prewarm skipped: {ex.Message}", typeof(FirefoxNmtTranslator));
        }
        finally
        {
            ReleaseLease();
        }
    }

    public Task<IReadOnlyList<string>> TranslateAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        IProgress<TranslatorProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => TranslateWithOptionsAsync(texts, fromLanguage: null, targetLanguage, isHtml: false, progress, cancellationToken: cancellationToken);

    public Task<IReadOnlyList<string>> TranslateAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        IProgress<TranslatorProgress>? progress,
        bool allowPartialFallback,
        Action<IReadOnlyList<int>>? onPartialFallback,
        CancellationToken cancellationToken)
        => TranslateWithOptionsAsync(
            texts,
            fromLanguage: null,
            targetLanguage,
            isHtml: false,
            progress,
            allowPartialFallback,
            onPartialFallback,
            cancellationToken);

    /// <summary>
    /// Translates <paramref name="texts"/> with explicit optional source language and HTML preservation,
    /// used by MTranServer-compatible local API endpoints.
    /// </summary>
    public async Task<IReadOnlyList<string>> TranslateWithOptionsAsync(
        IReadOnlyList<string> texts,
        string? fromLanguage,
        string targetLanguage,
        bool isHtml = false,
        IProgress<TranslatorProgress>? progress = null,
        bool allowPartialFallback = false,
        Action<IReadOnlyList<int>>? onPartialFallback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            throw new TranslatorException(Properties.Resources.tr_err_no_language);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        string toLang = ResolveLanguageCode(targetLanguage);
        string effectiveSource = string.IsNullOrWhiteSpace(fromLanguage) ? _sourceLanguage : fromLanguage.Trim();

        // Lease before creating the linked token: once leased, Dispose either
        // waits for this call or retires and defers teardown until it drains,
        // so _disposeCts/_service cannot be torn down underneath it.
        ObjectDisposedException.ThrowIf(!TryAcquireLease(onlyIfIdle: false), this);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            cancellationToken = linked.Token;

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

            int notifiedLoading = 0;
            int completed = 0;
            int attempted = 0;
            var failedIndices = new System.Collections.Concurrent.ConcurrentBag<int>();
            Exception? firstFailure = null;
            bool isAuto = string.Equals(effectiveSource, "auto", StringComparison.OrdinalIgnoreCase);
            string? explicitFrom = isAuto ? null : NormalizeSourceLanguage(effectiveSource);

            async Task TranslateItemAsync((int Index, string Text) item)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string fromLang = explicitFrom ?? DetectSourceLanguage(item.Text, toLang);
                if (string.Equals(fromLang, toLang, StringComparison.OrdinalIgnoreCase))
                {
                    results[item.Index] = item.Text;
                    int done = Interlocked.Increment(ref completed);
                    progress?.Report(new TranslatorProgress(done, work.Count));
                    return;
                }

                if (!_service.ModelManager.IsLanguagePairInstalled(fromLang, toLang)
                    && Interlocked.Exchange(ref notifiedLoading, 1) == 0)
                {
                    // A hint for the UI; a throwing subscriber must not
                    // fail the translation itself.
                    try
                    {
                        ModelLoading?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Snip FirefoxNmt ModelLoading subscriber failed: {ex.Message}", typeof(FirefoxNmtTranslator));
                    }
                }

                Interlocked.Increment(ref attempted);
                try
                {
                    string translated = await _service
                        .TranslateAsync(item.Text, fromLang, toLang, isHtml: isHtml, cancellationToken)
                        .ConfigureAwait(false);
                    if (allowPartialFallback && string.IsNullOrWhiteSpace(translated))
                    {
                        throw new TranslatorException(
                            Properties.Resources.tr_err_firefox_nmt_failed.Replace(
                                "{0}",
                                "empty translation",
                                StringComparison.Ordinal));
                    }

                    results[item.Index] = translated;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var failure = ex as TranslatorException ?? new TranslatorException(
                        Properties.Resources.tr_err_firefox_nmt_failed.Replace("{0}", ex.Message, StringComparison.Ordinal),
                        ex);
                    if (!allowPartialFallback)
                    {
                        throw failure;
                    }

                    // Keep the original line; the batch as a whole only
                    // fails when every attempted line failed (checked
                    // after WhenAll), so a broken model cannot pass as
                    // an all-original "success".
                    Interlocked.CompareExchange(ref firstFailure, failure, null);
                    failedIndices.Add(item.Index);
                    results[item.Index] = item.Text;
                }

                int count = Interlocked.Increment(ref completed);
                progress?.Report(new TranslatorProgress(count, work.Count));
            }

            if (work.Count == 1)
            {
                await TranslateItemAsync(work[0]).ConfigureAwait(false);
            }
            else
            {
                var tasks = new Task[work.Count];
                for (int i = 0; i < work.Count; i++)
                {
                    tasks[i] = TranslateItemAsync(work[i]);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            if (allowPartialFallback && !failedIndices.IsEmpty)
            {
                if (failedIndices.Count >= attempted && firstFailure != null)
                {
                    throw firstFailure;
                }

                var sorted = failedIndices.ToArray();
                Array.Sort(sorted);
                onPartialFallback?.Invoke(sorted);
            }

            return results;
        }
        finally
        {
            ReleaseLease();
        }
    }

    /// <summary>
    /// Maps free-text target language settings (e.g. <c>简体中文</c>, <c>English</c>, <c>ja</c>)
    /// to Mozilla Firefox NMT language codes.
    /// </summary>
    public static string ResolveLanguageCode(string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            throw new TranslatorException(Properties.Resources.tr_err_no_language);
        }

        string text = targetLanguage.Trim();
        string lower = text.ToLowerInvariant();

        if (lower is "zh-tw" or "zh-hk" or "zh-hant" || ContainsAny(lower, "繁体", "繁體", "正體", "正体", "traditional"))
        {
            return "zh-Hant";
        }

        if (lower is "zh" or "zh-cn" or "zh-sg" or "zh-hans" or "cmn"
            || ContainsAny(lower, "中文", "简体", "簡體", "汉语", "漢語", "chinese"))
        {
            return "zh-Hans";
        }

        if (lower is "en" or "en-us" or "en-gb" || ContainsAny(lower, "英", "english"))
        {
            return "en";
        }

        if (lower is "ja" or "jp" || ContainsAny(lower, "日", "japanese", "日本語"))
        {
            return "ja";
        }

        if (lower is "ko" or "kr" || ContainsAny(lower, "韩", "韓", "朝鲜", "한국", "한글", "korean"))
        {
            return "ko";
        }

        if (lower is "fr" || ContainsAny(lower, "法", "french", "français"))
        {
            return "fr";
        }

        if (lower is "de" || ContainsAny(lower, "德", "german", "deutsch"))
        {
            return "de";
        }

        if (lower is "es" || ContainsAny(lower, "西", "spanish", "español"))
        {
            return "es";
        }

        if (lower is "ru" || ContainsAny(lower, "俄", "russian"))
        {
            return "ru";
        }

        if (lower is "pt" || ContainsAny(lower, "葡", "portuguese"))
        {
            return "pt";
        }

        if (lower is "it" || ContainsAny(lower, "意", "italian"))
        {
            return "it";
        }

        if (lower is "nl" || ContainsAny(lower, "荷", "dutch"))
        {
            return "nl";
        }

        if (lower is "pl" || ContainsAny(lower, "波", "polish"))
        {
            return "pl";
        }

        if (lower is "vi" || ContainsAny(lower, "越", "vietnamese"))
        {
            return "vi";
        }

        if (lower is "ar" || ContainsAny(lower, "阿", "arabic"))
        {
            return "ar";
        }

        if (lower is "tr" || ContainsAny(lower, "土", "turkish"))
        {
            return "tr";
        }

        if (lower is "id" || ContainsAny(lower, "印尼", "indonesian"))
        {
            return "id";
        }

        if (lower is "uk" || ContainsAny(lower, "乌克兰", "烏克蘭", "ukrainian"))
        {
            return "uk";
        }

        if (lower is "cs" || ContainsAny(lower, "捷克", "czech"))
        {
            return "cs";
        }

        if (lower is "sv" || ContainsAny(lower, "瑞典", "swedish"))
        {
            return "sv";
        }

        if (lower is "da" || ContainsAny(lower, "丹麦", "丹麥", "danish"))
        {
            return "da";
        }

        if (lower is "fi" || ContainsAny(lower, "芬兰", "芬蘭", "finnish"))
        {
            return "fi";
        }

        if (lower is "nb" or "no" || ContainsAny(lower, "挪威", "norwegian"))
        {
            return "nb";
        }

        if (lower is "el" || ContainsAny(lower, "希腊", "希臘", "greek"))
        {
            return "el";
        }

        if (lower is "he" || ContainsAny(lower, "希伯来", "希伯來", "hebrew"))
        {
            return "he";
        }

        if (lower is "hu" || ContainsAny(lower, "匈牙利", "hungarian"))
        {
            return "hu";
        }

        if (lower is "ro" || ContainsAny(lower, "罗马尼亚", "羅馬尼亞", "romanian"))
        {
            return "ro";
        }

        if (lower is "bg" || ContainsAny(lower, "保加利亚", "保加利亞", "bulgarian"))
        {
            return "bg";
        }

        if (lower is "th" || ContainsAny(lower, "泰", "thai"))
        {
            return "th";
        }

        if (lower is "hi" || ContainsAny(lower, "印地", "hindi"))
        {
            return "hi";
        }

        if (Bcp47CodeRegex.IsMatch(text))
        {
            return lower;
        }

        throw new TranslatorException(
            Properties.Resources.tr_err_firefox_nmt_lang.Replace("{0}", text, StringComparison.Ordinal));
    }

    /// <summary>
    /// Normalizes a user-configured source language string (<c>auto</c> or language name/code).
    /// </summary>
    public static string NormalizeSourceLanguage(string sourceLanguage)
    {
        if (string.IsNullOrWhiteSpace(sourceLanguage)
            || string.Equals(sourceLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return "auto";
        }

        return ResolveLanguageCode(sourceLanguage);
    }

    /// <summary>
    /// Lightweight script-based source language detector for OCR text lines.
    /// </summary>
    public static string DetectSourceLanguage(string text, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Equals(targetLang, "en", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : "en";
        }

        int kana = 0;
        int hangul = 0;
        int cjk = 0;
        int cyrillic = 0;
        int arabic = 0;
        int devanagari = 0;
        int thai = 0;
        int greek = 0;
        int hebrew = 0;
        int germanChars = 0;
        int frenchChars = 0;
        int spanishChars = 0;
        int vietnameseChars = 0;

        foreach (char ch in text)
        {
            if ((ch >= '\u3040' && ch <= '\u309F') || (ch >= '\u30A0' && ch <= '\u30FF'))
            {
                kana++;
            }
            else if ((ch >= '\uAC00' && ch <= '\uD7AF') || (ch >= '\u1100' && ch <= '\u11FF'))
            {
                hangul++;
            }
            else if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
            {
                cjk++;
            }
            else if (ch >= '\u0400' && ch <= '\u04FF')
            {
                cyrillic++;
            }
            else if (ch >= '\u0600' && ch <= '\u06FF')
            {
                arabic++;
            }
            else if (ch >= '\u0900' && ch <= '\u097F')
            {
                devanagari++;
            }
            else if (ch >= '\u0E00' && ch <= '\u0E7F')
            {
                thai++;
            }
            else if (ch >= '\u0370' && ch <= '\u03FF')
            {
                greek++;
            }
            else if (ch >= '\u0590' && ch <= '\u05FF')
            {
                hebrew++;
            }
            else if (ch is 'ß' or 'ä' or 'ö' or 'ü' or 'Ä' or 'Ö' or 'Ü')
            {
                germanChars++;
            }
            else if (ch is 'ç' or 'ê' or 'è' or 'à' or 'â' or 'î' or 'ï' or 'ô' or 'ù' or 'û' or 'œ' or 'æ')
            {
                frenchChars++;
            }
            else if (ch is 'ñ' or '¿' or '¡')
            {
                spanishChars++;
            }
            else if (ch is 'ă' or 'đ' or 'ơ' or 'ư' or 'Ă' or 'Đ' or 'Ơ' or 'Ư')
            {
                vietnameseChars++;
            }
        }

        if (kana > 0)
        {
            return "ja";
        }

        if (hangul > 0)
        {
            return "ko";
        }

        if (cjk > 0)
        {
            return "zh-Hans";
        }

        if (cyrillic > 0)
        {
            return "ru";
        }

        if (arabic > 0)
        {
            return "ar";
        }

        if (devanagari > 0)
        {
            return "hi";
        }

        if (thai > 0)
        {
            return "th";
        }

        if (greek > 0)
        {
            return "el";
        }

        if (hebrew > 0)
        {
            return "he";
        }

        if (vietnameseChars > 0)
        {
            return "vi";
        }

        if (spanishChars > 0)
        {
            return "es";
        }

        if (germanChars > 0 && frenchChars == 0)
        {
            return "de";
        }

        if (frenchChars > 0)
        {
            return "fr";
        }

        return "en";
    }

    /// <summary>
    /// Non-blocking: marks this instance disposed, cancels in-flight calls and
    /// schedules asynchronous teardown. Never waits synchronously (the old
    /// implementation blocked the caller for up to 5 s and then disposed the
    /// ONNX sessions even if inference was still running natively). If calls
    /// do not drain within the grace period the instance is only marked
    /// retired; the sessions are released when the last lease drains.
    /// </summary>
    public void Dispose()
    {
        SafeFireAndForget.Run(() => DisposeAsync().AsTask(), "FirefoxNmtTranslator.DisposeAsync", typeof(FirefoxNmtTranslator));
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_disposeLock)
        {
            if (_disposeTask != null)
            {
                return new ValueTask(_disposeTask);
            }

            _disposed = true;
            _drainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_activeCalls == 0)
            {
                _drainedTcs.TrySetResult();
            }

            disposeTask = DisposeCoreAsync(_drainedTcs.Task);
            _disposeTask = disposeTask;
        }

        // Cancel outside the lock: cancellation callbacks run synchronously
        // on this thread and may release leases (which take the lock).
        _disposeCts.Cancel();
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync(Task drained)
    {
        // Started under _disposeLock; yield so no teardown runs synchronously there.
        await Task.Yield();

        // Bounded grace period for in-flight calls to observe cancellation.
        Task completed = await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        if (completed != drained)
        {
            // Do NOT force-dispose: a native InferenceSession.Run may still be
            // executing and tearing the session down under it can crash the
            // host process. Finish teardown in the background once the
            // reference count reaches zero.
            Log.Warn(
                "Snip FirefoxNmt dispose timed out with calls still in flight; sessions will be released when they drain.",
                typeof(FirefoxNmtTranslator));
            SafeFireAndForget.Run(() => DisposeWhenDrainedAsync(drained), "FirefoxNmtTranslator.DisposeWhenDrainedAsync", typeof(FirefoxNmtTranslator));
            return;
        }

        await DisposeServiceAsync().ConfigureAwait(false);
    }

    private async Task DisposeWhenDrainedAsync(Task drained)
    {
        try
        {
            await drained.ConfigureAwait(false);
            await DisposeServiceAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip FirefoxNmt retired dispose warning: {ex.Message}", typeof(FirefoxNmtTranslator));
        }
    }

    private async Task DisposeServiceAsync()
    {
        try
        {
            await _service.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip FirefoxNmt dispose warning: {ex.Message}", typeof(FirefoxNmtTranslator));
        }

        _disposeCts.Dispose();
    }

    private bool TryAcquireLease(bool onlyIfIdle)
    {
        lock (_disposeLock)
        {
            if (_disposed || (onlyIfIdle && _activeCalls > 0))
            {
                return false;
            }

            _activeCalls++;
            return true;
        }
    }

    private void ReleaseLease()
    {
        Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);
        lock (_disposeLock)
        {
            _activeCalls--;
            if (_activeCalls == 0)
            {
                _drainedTcs?.TrySetResult();
            }
        }
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (string needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$")]
    private static partial Regex CreateBcp47CodeRegex();
}
