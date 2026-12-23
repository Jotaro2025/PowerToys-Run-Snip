// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Translates short OCR lines / paragraphs into a target language.</summary>
public interface ITranslator
{
    /// <summary>
    /// Translates <paramref name="texts"/> in order into <paramref name="targetLanguage"/>.
    /// Returns one translated string per input (same count and order).
    /// <paramref name="progress"/> may receive per-line ticks while work proceeds.
    /// </summary>
    Task<IReadOnlyList<string>> TranslateAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        IProgress<TranslatorProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="TranslateAsync(IReadOnlyList{string}, string, IProgress{TranslatorProgress}, CancellationToken)"/>,
    /// but when <paramref name="allowPartialFallback"/> is set, a line whose
    /// translation fails keeps its original text instead of failing the
    /// whole batch, and <paramref name="onPartialFallback"/> receives the
    /// indices (into <paramref name="texts"/>) that fell back. If every
    /// line that needed translation fails, the first failure is thrown —
    /// a broken model/offline state must not masquerade as a successful
    /// all-original result. Same-language lines kept verbatim do not count
    /// as fallbacks. The default implementation ignores the fallback
    /// options (all-or-nothing).
    /// </summary>
    Task<IReadOnlyList<string>> TranslateAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        IProgress<TranslatorProgress>? progress,
        bool allowPartialFallback,
        Action<IReadOnlyList<int>>? onPartialFallback,
        CancellationToken cancellationToken)
        => TranslateAsync(texts, targetLanguage, progress, cancellationToken);
}
