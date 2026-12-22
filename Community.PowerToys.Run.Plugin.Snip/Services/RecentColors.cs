// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// The custom annotation colors the user picked most recently, persisted as
/// a comma-separated <c>#RRGGBB</c> list in the hidden
/// <see cref="SnipSettings.RecentColors"/> option (most recent first,
/// de-duplicated, capped). Pure functions so the policy is unit-testable.
/// </summary>
public static class RecentColors
{
    /// <summary>How many recent custom colors are kept.</summary>
    public const int MaxCount = 8;

    /// <summary>Parses the persisted list, skipping invalid entries.</summary>
    public static List<Color> Parse(string? persisted)
    {
        var colors = new List<Color>();
        if (string.IsNullOrWhiteSpace(persisted))
        {
            return colors;
        }

        foreach (string part in persisted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var color = SnipSettings.ParseColorHexOrDefault(part, Colors.Transparent);
            if (color != Colors.Transparent && !colors.Contains(color))
            {
                colors.Add(color);
                if (colors.Count >= MaxCount)
                {
                    break;
                }
            }
        }

        return colors;
    }

    /// <summary>Serializes colors back to the persisted comma-separated form.</summary>
    public static string Serialize(IEnumerable<Color> colors)
    {
        ArgumentNullException.ThrowIfNull(colors);
        var parts = new List<string>();
        foreach (var color in colors)
        {
            string hex = SnipSettings.FormatColorHex(color);
            if (!parts.Contains(hex))
            {
                parts.Add(hex);
                if (parts.Count >= MaxCount)
                {
                    break;
                }
            }
        }

        return string.Join(",", parts);
    }

    /// <summary>
    /// Returns the persisted list with <paramref name="color"/> moved to the
    /// front (added when new, de-duplicated, capped at <see cref="MaxCount"/>).
    /// </summary>
    public static string Add(string? persisted, Color color)
    {
        var colors = Parse(persisted);
        colors.Remove(color);
        colors.Insert(0, color);
        return Serialize(colors);
    }
}
