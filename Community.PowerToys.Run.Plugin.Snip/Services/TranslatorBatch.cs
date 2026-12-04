// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Numbered-line batching for multi-segment translation: one prompt → N aligned replies.
/// </summary>
internal static partial class TranslatorBatch
{
    /// <summary>HTTP OpenAI-compatible: larger batches (one round-trip is expensive).</summary>
    public const int HttpMaxLines = 20;

    public const int HttpMaxChars = 3500;

    /// <summary>
    /// Requests in flight for remote translators. Three keeps a long page's
    /// wall-clock time close to one third without tripping common QPS limits
    /// (Tencent's default is 5 QPS).
    /// </summary>
    public const int MaxConcurrentHttpChunks = 3;

    /// <summary>
    /// HyMT2Sharp in-process: moderate chunks amortize the repeated instruction
    /// prefill without triggering Windows Vulkan TDR (2s timeout) on dense pages.
    /// </summary>
    public const int HyMtMaxLines = 6;

    public const int HyMtMaxChars = 1000;

    private static string? _pendingPartialWarning;

    [GeneratedRegex(@"^\s*(\d+)\s*[\.\)\:\、]\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedLineRegex();

    /// <summary>
    /// Builds a prompt that asks for numbered translations matching 1..N input lines (already non-empty).
    /// </summary>
    public static string BuildNumberedPrompt(string targetLanguage, IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        if (lines.Count == 0)
        {
            throw new ArgumentException("At least one line is required.", nameof(lines));
        }

        var sb = new StringBuilder();
        if (IsSimplifiedChinese(targetLanguage))
        {
            sb.AppendLine("请将以下编号行逐条翻译为简体中文（必须使用简体汉字，不要使用繁体字；保持简洁，长度尽量接近原文，保留原有标点，不要添加感叹号），保持相同的编号和顺序。每条一行，仅输出编号和译文，不要添加任何解释：");
        }
        else
        {
            sb.Append("Translate each of the following numbered lines into ")
                .Append(targetLanguage)
                .Append(" concisely (keep length close to the original for UI/image overlay, preserve original punctuation without adding exclamation marks), keeping the same numbers and order. Reply with one numbered line per input, without additional explanation:")
                .AppendLine();
        }

        for (int i = 0; i < lines.Count; i++)
        {
            sb.Append(i + 1)
                .Append(". ")
                .Append(lines[i] ?? string.Empty)
                .AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Tries to parse a numbered reply into <paramref name="expectedCount"/> strings (1-based indices).
    /// Returns false when alignment cannot be recovered safely.
    /// </summary>
    public static bool TryParseNumberedReply(string reply, int expectedCount, out string[]? translations)
    {
        translations = null;
        if (expectedCount <= 0 || string.IsNullOrWhiteSpace(reply))
        {
            return false;
        }

        var map = new Dictionary<int, string>();

        // EnumerateLines handles \r\n / \n / \r without Replace+Split allocations.
        foreach (var rawLine in reply.AsSpan().EnumerateLines())
        {
            // Regex group capture still needs a string; per-line alloc beats whole-reply Replace+Split.
            var m = NumberedLineRegex().Match(rawLine.ToString());
            if (!m.Success)
            {
                continue;
            }

            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            {
                continue;
            }

            if (n < 1 || n > expectedCount)
            {
                continue;
            }

            // First wins if the model repeats a number.
            map.TryAdd(n, m.Groups[2].Value.Trim());
        }

        if (map.Count != expectedCount)
        {
            return false;
        }

        translations = new string[expectedCount];
        for (int i = 1; i <= expectedCount; i++)
        {
            if (!map.TryGetValue(i, out var t))
            {
                return false;
            }

            translations[i - 1] = t;
        }

        return true;
    }

    /// <summary>
    /// Splits non-empty work items into chunks limited by line count and total character size.
    /// Each item is (originalIndex, text).
    /// </summary>
    public static List<List<(int Index, string Text)>> Chunk(
        IReadOnlyList<(int Index, string Text)> items,
        int maxLines,
        int maxChars)
    {
        ArgumentNullException.ThrowIfNull(items);
        var chunks = new List<List<(int Index, string Text)>>();
        if (items.Count == 0)
        {
            return chunks;
        }

        List<(int Index, string Text)>? current = null;
        int currentChars = 0;
        foreach (var item in items)
        {
            int len = item.Text?.Length ?? 0;
            bool needNew = current == null
                || current.Count >= maxLines
                || (current.Count > 0 && currentChars + len > maxChars);
            if (needNew)
            {
                current = new List<(int Index, string Text)>();
                chunks.Add(current);
                currentChars = 0;
            }

            current!.Add(item);
            currentChars += len;
        }

        return chunks;
    }

    /// <summary>Collects non-empty (index, text) pairs from a source list.</summary>
    public static List<(int Index, string Text)> CollectNonEmpty(IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var list = new List<(int Index, string Text)>(texts.Count);
        for (int i = 0; i < texts.Count; i++)
        {
            var t = texts[i] ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(t))
            {
                list.Add((i, t));
            }
        }

        return list;
    }

    /// <summary>
    /// Records that <paramref name="failedCount"/> of <paramref name="totalCount"/> lines
    /// fell back to their original source text during a multi-line translation.
    /// </summary>
    public static void RecordPartialFallback(int failedCount, int totalCount)
    {
        if (failedCount <= 0 || totalCount <= 0)
        {
            return;
        }

        string msg = Properties.Resources.tr_status_partial_fallback
            .Replace("{0}", failedCount.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal)
            .Replace("{1}", totalCount.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
        Interlocked.Exchange(ref _pendingPartialWarning, msg);
    }

    /// <summary>Consumes and clears the most recent partial-fallback warning message, if any.</summary>
    public static string? ConsumePartialFallbackWarning()
        => Interlocked.Exchange(ref _pendingPartialWarning, null);

    /// <summary>
    /// Formats source and translated lines as interleaved bilingual text (<c>source</c> followed by <c>translation</c>).
    /// </summary>
    public static string FormatBilingualText(IReadOnlyList<string> sources, IReadOnlyList<string> translations)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(translations);

        int count = Math.Max(sources.Count, translations.Count);
        if (count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            string src = i < sources.Count ? (sources[i]?.Trim() ?? string.Empty) : string.Empty;
            string dst = i < translations.Count ? (translations[i]?.Trim() ?? string.Empty) : string.Empty;
            if (src.Length == 0 && dst.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.AppendLine().AppendLine();
            }

            if (src.Length > 0 && dst.Length > 0)
            {
                sb.Append(src).AppendLine().Append(dst);
            }
            else
            {
                sb.Append(src.Length > 0 ? src : dst);
            }
        }

        return sb.ToString();
    }

    private static bool IsSimplifiedChinese(string targetLanguage)
    {
        string trimmed = targetLanguage.Trim();
        return trimmed.Contains('简', StringComparison.Ordinal)
            || trimmed.Equals("中文", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-cn", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-hans", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("simplified chinese", StringComparison.OrdinalIgnoreCase);
    }
}
