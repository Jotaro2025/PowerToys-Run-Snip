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
}

/// <summary>Optional capability for translators that accept an image directly (zero OCR dependency).</summary>
public interface IMultimodalImageTranslator
{
    /// <summary>
    /// Recognizes and translates text directly from PNG bytes into <paramref name="targetLanguage"/>.
    /// </summary>
    Task<string> TranslateImageAsync(
        byte[] pngBytes,
        string targetLanguage,
        CancellationToken cancellationToken = default);
}
