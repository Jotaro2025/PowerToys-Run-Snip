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
using System.Text;
using System.Text.RegularExpressions;

namespace FirefoxNmt.Core;

internal static partial class TextProcessing
{
    private static readonly Regex TranslatableRegex = MyTranslatableRegex();
    private static readonly Regex ProtectedRegex = MyProtectedRegex();
    private static readonly Regex SentenceEndRegex = MySentenceEndRegex();
    private static readonly Regex BreakLineRegex = MyBreakLineRegex();
    private static readonly Regex HtmlTagRegex = MyHtmlTagRegex();

    [GeneratedRegex(@"[\p{L}\p{M}]")]
    private static partial Regex MyTranslatableRegex();

    // Protects {0}, [1], regional indicator pairs, and common emoji/pictographs.
    [GeneratedRegex(@"(\{\d+\}|\[\d+\]|(?:\uD83C[\uDDE6-\uDDFF]){2}|[\uD83C-\uDBFF][\uDC00-\uDFFF](?:\uFE0F|\u200D[\uD83C-\uDBFF][\uDC00-\uDFFF]\uFE0F?)*)")]
    private static partial Regex MyProtectedRegex();

    [GeneratedRegex(@"(?<=[.!?。！？；;\n])\s+")]
    private static partial Regex MySentenceEndRegex();

    [GeneratedRegex(@"[\r\n\t]+")]
    private static partial Regex MyBreakLineRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex MyHtmlTagRegex();

    public static bool IsTranslatable(string text)
        => !string.IsNullOrEmpty(text) && TranslatableRegex.IsMatch(text);

    public static (string Before, string Content, string After)? SplitOuterWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        if (start == text.Length) return null;
        int end = text.Length;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return (text[..start], text[start..end], text[end..]);
    }

    public static string[] SplitProtected(string text)
        => ProtectedRegex.Split(text);

    public static bool HasProtectedTokens(string text)
        => ProtectedRegex.IsMatch(text);

    public static string[] SplitSentences(string content)
    {
        var parts = SentenceEndRegex.Split(content)
            .Where(static s => s.Length > 0)
            .ToArray();

        if (parts.Length <= 1 && content.Length >= 2)
        {
            int mid = content.Length / 2;
            for (int i = mid; i > mid / 2; i--)
            {
                if (char.IsWhiteSpace(content[i]))
                {
                    mid = i + 1;
                    break;
                }
            }
            if (mid > 0 && mid < content.Length)
                return [content[..mid], content[mid..]];
        }
        return parts.Length > 0 ? parts : [content];
    }

    public static (string Left, string Right)? SplitForRecovery(string text)
    {
        if (text.Length < 2) return null;
        double midpoint = text.Length / 2.0;

        var breaks = new List<int>();
        foreach (Match m in BreakLineRegex.Matches(text))
        {
            int idx = m.Index > 0 ? m.Index : m.Index + m.Length;
            if (idx > 0 && idx < text.Length) breaks.Add(idx);
        }
        if (breaks.Count > 0)
        {
            int split = breaks.MinBy(i => Math.Abs(i - midpoint));
            return (text[..split], text[split..]);
        }

        var sentenceBounds = new List<int>();
        foreach (Match m in SentenceEndRegex.Matches(text))
        {
            if (m.Index > 0 && m.Index < text.Length) sentenceBounds.Add(m.Index);
        }
        if (sentenceBounds.Count > 0)
        {
            int split = sentenceBounds.MinBy(i => Math.Abs(i - midpoint));
            return (text[..split], text[split..]);
        }

        int mid = text.Length / 2;
        for (int offset = 0; offset < mid; offset++)
        {
            if (mid + offset < text.Length && char.IsWhiteSpace(text[mid + offset]))
                return (text[..(mid + offset)], text[(mid + offset)..]);
            if (mid - offset > 0 && char.IsWhiteSpace(text[mid - offset]))
                return (text[..(mid - offset)], text[(mid - offset)..]);
        }

        if (char.IsHighSurrogate(text[mid - 1]) && char.IsLowSurrogate(text[mid]))
            mid = mid + 1 < text.Length ? mid + 1 : mid - 1;

        return mid > 0 && mid < text.Length ? (text[..mid], text[mid..]) : null;
    }

    public static bool IsCjkLanguage(string? lang) => lang is not null &&
        (lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
         || lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
         || lang.StartsWith("ko", StringComparison.OrdinalIgnoreCase));

    public static bool NeedsSpaceBetween(string left, string right, string? targetLang)
    {
        if (string.IsNullOrEmpty(left))
            return false;
        return NeedsSpaceBetween(left[^1], right, targetLang);
    }

    public static bool NeedsSpaceBetween(char leftLastChar, string right, string? targetLang)
    {
        if (string.IsNullOrEmpty(right) || IsCjkLanguage(targetLang))
            return false;

        char first = right[0];
        bool leftEndsWordOrPunct = char.IsLetterOrDigit(leftLastChar) || leftLastChar is '.' or '!' or '?' or ';' or ':' or '。' or '！' or '？' or '；' or '：' or ')' or ']' or '}';
        bool rightStartsWord = char.IsLetterOrDigit(first);
        return leftEndsWordOrPunct && rightStartsWord;
    }

    public static async Task<string> TranslateHtmlAsync(
        string html,
        Func<string, Task<string>> translateTextAsync)
    {
        var matches = HtmlTagRegex.Matches(html);
        if (matches.Count == 0)
            return EscapeHtmlText(await translateTextAsync(html));

        var sb = new StringBuilder(html.Length);
        int cursor = 0;
        int blockedDepth = 0;
        var blockedTags = new Stack<string>();

        foreach (Match m in matches)
        {
            if (m.Index > cursor)
            {
                string textNode = html[cursor..m.Index];
                if (blockedDepth == 0 && !string.IsNullOrWhiteSpace(textNode))
                {
                    string translated = await translateTextAsync(textNode);
                    sb.Append(EscapeHtmlText(translated));
                }
                else
                {
                    sb.Append(textNode);
                }
            }

            string tag = m.Value;
            sb.Append(tag);

            if (!tag.StartsWith("<!--", StringComparison.Ordinal) && !tag.StartsWith("<!", StringComparison.Ordinal))
            {
                bool isClosing = tag.StartsWith("</", StringComparison.Ordinal);
                bool isSelfClosing = tag.EndsWith("/>", StringComparison.Ordinal);
                string tagName = ExtractTagName(tag);

                if (isClosing)
                {
                    if (blockedTags.Count > 0 && string.Equals(blockedTags.Peek(), tagName, StringComparison.OrdinalIgnoreCase))
                    {
                        blockedTags.Pop();
                        blockedDepth--;
                    }
                }
                else if (!isSelfClosing && IsBlockedTag(tagName, tag))
                {
                    blockedTags.Push(tagName);
                    blockedDepth++;
                }
            }

            cursor = m.Index + m.Length;
        }

        if (cursor < html.Length)
        {
            string tail = html[cursor..];
            if (blockedDepth == 0 && !string.IsNullOrWhiteSpace(tail))
                sb.Append(EscapeHtmlText(await translateTextAsync(tail)));
            else
                sb.Append(tail);
        }

        return sb.ToString();
    }

    private static string ExtractTagName(string tag)
    {
        int i = tag.StartsWith("</", StringComparison.Ordinal) ? 2 : 1;
        int start = i;
        while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '>' && tag[i] != '/') i++;
        return tag[start..i];
    }

    private static bool IsBlockedTag(string tagName, string fullTag)
    {
        if (tagName.Equals("script", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("style", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("noscript", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("template", StringComparison.OrdinalIgnoreCase))
            return true;

        if (fullTag.Contains("translate=\"no\"", StringComparison.OrdinalIgnoreCase)
            || fullTag.Contains("translate='no'", StringComparison.OrdinalIgnoreCase))
            return true;

        return Regex.IsMatch(fullTag, @"\bclass\s*=\s*[""'][^""']*\bnotranslate\b", RegexOptions.IgnoreCase);
    }

    private static string EscapeHtmlText(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
