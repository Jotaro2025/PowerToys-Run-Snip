// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Shared prompt style from HyMT2Sharp docs.</summary>
internal static class TranslatorPrompts
{
    internal static bool IsSimplifiedChinese(string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            return false;
        }

        string t = targetLanguage.Trim();
        return t.Contains("简体", StringComparison.Ordinal)
            || t.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || t.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || t.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Simplified Chinese", StringComparison.OrdinalIgnoreCase);
    }

    public static string Build(string targetLanguage, string text)
    {
        if (IsSimplifiedChinese(targetLanguage))
        {
            return $"请将以下文本翻译为简体中文（必须使用简体汉字，不要使用繁体字；保持简洁，长度尽量接近原文，保留原有标点，不要添加感叹号或任何解释）：\n{text}";
        }

        return $"Translate the following text into {targetLanguage} concisely (keep length close to the original for UI/image overlay, preserve original punctuation without adding exclamation marks), without additional explanation:\n{text}";
    }

    public static string BuildImagePrompt(string targetLanguage)
        => IsSimplifiedChinese(targetLanguage)
            ? "请将图片中的所有可见文字翻译为简体中文（必须使用简体汉字，不要使用繁体字）。自然保留段落结构，直接输出译文，不要进行任何解释。"
            : $"Translate all visible text in this image into {targetLanguage}. Preserve paragraph structure naturally and output only the translated text without additional explanation.";
}
