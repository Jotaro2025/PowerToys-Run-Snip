// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Shared prompt style from HyMT2Sharp docs.</summary>
internal static class TranslatorPrompts
{
    public static string Build(string targetLanguage, string text)
        => $"Translate the following text into {targetLanguage} concisely (keep length close to the original for UI/image overlay, preserve original punctuation without adding exclamation marks), without additional explanation:\n{text}";

    public static string BuildImagePrompt(string targetLanguage)
        => $"Translate all visible text in this image into {targetLanguage}. Preserve paragraph structure naturally and output only the translated text without additional explanation.";
}
