// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Expands the user-configured save file-name template into a safe base name
/// (no directory, no extension). Supported placeholders (case-insensitive):
/// <c>{date}</c> (yyyyMMdd), <c>{time}</c> (HHmmss),
/// <c>{datetime}</c> (yyyyMMdd_HHmmss), <c>{ms}</c> (fff),
/// <c>{width}</c> / <c>{height}</c> (final image pixels) and
/// <c>{seq}</c> / <c>{seq:000}</c> (collision sequence, optionally
/// zero-padded). Unknown placeholders are left literal. An empty template
/// means the historical <c>snapshot_yyyyMMdd_HHmmss_fff</c> name.
/// </summary>
public static partial class FileNameTemplate
{
    /// <summary>Template equivalent to the historical default name; shown as the settings placeholder.</summary>
    public const string DefaultTemplate = "snapshot_{date}_{time}_{ms}";

    /// <summary>Longest base name produced; keeps the full path well under Windows limits.</summary>
    public const int MaxBaseNameLength = 180;

    private static readonly string[] KnownExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff"];

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    [GeneratedRegex(@"\{(date|time|datetime|ms|width|height|seq(?::0{1,6})?)\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    // Must stay in lockstep with the seq alternative above: a template like
    // {sequence} or {seq:0000000} (7 zeros) is left literal by Expand, so
    // it must not be treated as sequence-bearing here either — otherwise
    // collision probing would spin over sequence values that never appear
    // in the produced name.
    [GeneratedRegex(@"\{seq(?::0{1,6})?\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SequenceRegex();

    /// <summary>
    /// True when the template carries a <c>{seq}</c> / <c>{seq:000}</c>
    /// placeholder that <see cref="Expand"/> actually substitutes.
    /// </summary>
    public static bool UsesSequence(string? template)
        => !string.IsNullOrWhiteSpace(template)
            && SequenceRegex().IsMatch(template);

    /// <summary>
    /// Expands <paramref name="template"/> and sanitizes the result into a
    /// base name. <paramref name="sequence"/> is the value substituted for
    /// <c>{seq}</c> (callers probing for a free file pass 1, 2, …).
    /// A template that expands to nothing usable falls back to
    /// <see cref="DefaultTemplate"/>.
    /// </summary>
    public static string Expand(string? template, DateTime now, int width, int height, int sequence = 1)
    {
        string effective = string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template.Trim();
        string expanded = PlaceholderRegex().Replace(effective, match =>
        {
            string token = match.Groups[1].Value;
            if (token.StartsWith("seq", StringComparison.OrdinalIgnoreCase))
            {
                int pad = token.Length > 4 ? token.Length - 4 : 0; // "seq:" + zeros
                return sequence.ToString("D" + Math.Max(1, pad).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            }

            return token.ToLowerInvariant() switch
            {
                "date" => now.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                "time" => now.ToString("HHmmss", CultureInfo.InvariantCulture),
                "datetime" => now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture),
                "ms" => now.ToString("fff", CultureInfo.InvariantCulture),
                "width" => Math.Max(0, width).ToString(CultureInfo.InvariantCulture),
                "height" => Math.Max(0, height).ToString(CultureInfo.InvariantCulture),
                _ => match.Value,
            };
        });

        string sanitized = SanitizeBaseName(expanded);
        return sanitized.Length == 0
            ? SanitizeBaseName(ExpandDefault(now))
            : sanitized;
    }

    /// <summary>
    /// Makes an arbitrary string safe as a Windows file base name: invalid
    /// characters (including path separators) become <c>_</c>, a trailing
    /// known image extension is stripped (the real extension is appended by
    /// the caller), trailing dots/spaces are trimmed, reserved device names
    /// are prefixed, and the result is length-capped.
    /// </summary>
    public static string SanitizeBaseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            builder.Append(c < 0x20 || Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string result = builder.ToString().Trim().TrimEnd('.', ' ');
        foreach (string ext in KnownExtensions)
        {
            if (result.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                // A name that is only an extension (".png") has no base
                // name at all: strip it to empty so Expand falls back to
                // the default instead of producing ".png.png".
                result = result[..^ext.Length].TrimEnd('.', ' ');
                break;
            }
        }

        result = Truncate(result, MaxBaseNameLength);

        // Reserved device names apply to the part before the first dot.
        string head = result.Split('.')[0];
        foreach (string reserved in ReservedNames)
        {
            if (head.Equals(reserved, StringComparison.OrdinalIgnoreCase))
            {
                // Prefix within the cap, not on top of it.
                result = "_" + Truncate(result, MaxBaseNameLength - 1);
                break;
            }
        }

        return result;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value.TrimEnd('.', ' ');
        }

        int length = maxLength;

        // Never split a surrogate pair: a lone surrogate is not a valid
        // file-name character on Windows.
        if (char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        return value[..length].TrimEnd('.', ' ');
    }

    private static string ExpandDefault(DateTime now)
        => string.Format(CultureInfo.InvariantCulture, "snapshot_{0:yyyyMMdd_HHmmss_fff}", now);
}
