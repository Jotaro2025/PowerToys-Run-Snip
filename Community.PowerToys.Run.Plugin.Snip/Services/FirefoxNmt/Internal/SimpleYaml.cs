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
using System.Globalization;

namespace FirefoxNmt.Internal;

/// <summary>
/// Lightweight YAML parser for Marian <c>special:model.yml</c> metadata.
/// </summary>
internal static class SimpleYaml
{
    public static Dictionary<string, object?> Parse(string yamlText)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        string? currentListKey = null;

        using var reader = new StringReader(yamlText);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = StripComment(rawLine).TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("---", StringComparison.Ordinal) || trimmed.StartsWith("...", StringComparison.Ordinal))
                continue;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) && currentListKey is not null)
            {
                if (result[currentListKey] is List<object?> list)
                    list.Add(ParseScalar(trimmed[2..].Trim()));
                continue;
            }

            currentListKey = null;
            int colonIdx = trimmed.IndexOf(':');
            if (colonIdx <= 0)
                continue;

            string key = Unquote(trimmed[..colonIdx].Trim());
            string rest = trimmed[(colonIdx + 1)..].Trim();

            if (rest.Length == 0)
            {
                var list = new List<object?>();
                result[key] = list;
                currentListKey = key;
            }
            else if (rest.StartsWith('[') && rest.EndsWith(']'))
            {
                string inner = rest[1..^1].Trim();
                var list = new List<object?>();
                if (inner.Length > 0)
                {
                    foreach (string item in inner.Split(','))
                        list.Add(ParseScalar(item.Trim()));
                }
                result[key] = list;
            }
            else
            {
                result[key] = ParseScalar(rest);
            }
        }

        return result;
    }

    private static string StripComment(string line)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return line[..i];
        }
        return line;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1];
        return s;
    }

    private static object? ParseScalar(string s)
    {
        if (s is "" or "null" or "~") return null;
        if (s is "true" or "True" or "TRUE") return true;
        if (s is "false" or "False" or "FALSE") return false;
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        return Unquote(s);
    }
}
