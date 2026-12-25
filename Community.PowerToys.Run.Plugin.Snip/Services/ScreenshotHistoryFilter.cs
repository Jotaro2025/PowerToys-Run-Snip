// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Keyword filter for the screenshot-history window. Every whitespace token
/// must match: a date fragment ("2026-12", "12-23"), a size ("1920x1080"
/// or a single dimension), a source name in either UI language
/// ("clipboard" / "剪贴板"), or a relative range ("today" / "今天",
/// "yesterday" / "昨天", "week" / "本周", "month" / "本月").
/// </summary>
internal static class ScreenshotHistoryFilter
{
    public static List<ScreenshotHistoryEntry> Filter(
        IReadOnlyList<ScreenshotHistoryEntry> entries,
        string? query,
        DateTimeOffset nowLocal)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (string.IsNullOrWhiteSpace(query))
        {
            return entries.ToList();
        }

        string[] tokens = query.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return entries.Where(entry => tokens.All(token => MatchesToken(entry, token, nowLocal))).ToList();
    }

    private static bool MatchesToken(ScreenshotHistoryEntry entry, string token, DateTimeOffset nowLocal)
    {
        DateTimeOffset createdLocal = entry.CreatedUtc.ToLocalTime();
        switch (token.ToLowerInvariant())
        {
            case "today":
            case "今天":
                return createdLocal.Date == nowLocal.Date;
            case "yesterday":
            case "昨天":
                return createdLocal.Date == nowLocal.Date.AddDays(-1);
            case "week":
            case "本周":
            case "近7天":
                return createdLocal >= nowLocal.AddDays(-7) && createdLocal <= nowLocal;
            case "month":
            case "本月":
                return createdLocal.Year == nowLocal.Year && createdLocal.Month == nowLocal.Month;
            case "pinned":
            case "starred":
            case "fav":
            case "favorite":
            case "收藏":
            case "置顶":
            case "星标":
                return entry.IsPinned;
        }

        // Date/size spellings users actually type: ISO and slash dates,
        // Chinese 年/月/日 fragments, and x / × / * size separators.
        string haystack = string.Create(
            CultureInfo.InvariantCulture,
            $"{createdLocal:yyyy-MM-dd HH:mm} {createdLocal:yyyy/MM/dd} {createdLocal:M/d} {createdLocal.Year}年{createdLocal.Month}月{createdLocal.Day}日 {createdLocal.Month}月{createdLocal.Day}日 {entry.PixelWidth}x{entry.PixelHeight} {entry.PixelWidth}×{entry.PixelHeight} {entry.PixelWidth}*{entry.PixelHeight} {entry.PixelWidth} {entry.PixelHeight} {OriginNames(entry.Origin)}");
        return haystack.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private static string OriginNames(ImageEditOrigin origin) => origin switch
    {
        ImageEditOrigin.Clipboard => "clipboard 剪贴板",
        ImageEditOrigin.File => "file 文件",
        ImageEditOrigin.History => "history 历史",
        _ => "capture screenshot 截图",
    };
}
